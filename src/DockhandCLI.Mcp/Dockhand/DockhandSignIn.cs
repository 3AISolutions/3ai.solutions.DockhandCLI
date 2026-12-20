using System.Globalization;
using System.Net;
using DockhandCLI.Core.Interfaces;
using DockhandCLI.Core.Models;
using DockhandCLI.Core.Services;
using DockhandCLI.Mcp.Data;
using DockhandCLI.Mcp.Options;
using Microsoft.Extensions.Options;

namespace DockhandCLI.Mcp.Dockhand;

/// <summary>The AI app the user is connecting, as the sign-in page knows it.</summary>
public sealed record SignInClient(string ClientId, string Name);

/// <summary>The outcome of a sign-in attempt on the connect page.</summary>
public abstract record SignInOutcome
{
    private SignInOutcome()
    {
    }

    public sealed record Succeeded(DockhandCredential Credential) : SignInOutcome;

    /// <summary>The password was right and Dockhand wants a second factor.</summary>
    public sealed record MfaRequired(string? Message) : SignInOutcome;

    public sealed record Failed(string Message) : SignInOutcome;
}

/// <summary>
/// Signs a user in to Dockhand for a new MCP connection and stores the Dockhand API token the connection will use.
/// </summary>
/// <remarks>
/// With a username and password this is the CLI's <c>endpoint auth</c> flow: log in for a session, create an API
/// token named after the AI app, log the session out. The password is used for those requests only and never
/// stored. With a pasted token, the token is checked with one authenticated request and stored as it is.
/// </remarks>
public sealed class DockhandSignIn(
    DockhandConnection connection,
    DockhandAuthStatus authStatus,
    SignInThrottle throttle,
    CredentialStore credentials,
    IOptions<DockhandSettings> settings,
    TimeProvider time,
    ILogger<DockhandSignIn> logger)
{
    private static readonly TimeSpan CleanupBudget = TimeSpan.FromSeconds(10);

    public async Task<SignInOutcome> PasswordAsync(
        string username, string password, string? mfaCode, SignInClient client, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        username = username.Trim();
        if (username.Length == 0 || password.Length == 0)
        {
            return new SignInOutcome.Failed("Enter your Dockhand username and password.");
        }

        if (await RequireAuthEnabledAsync(cancellationToken).ConfigureAwait(false) is { } refusal)
        {
            return refusal;
        }

        var api = connection.Create(null);
        var hasMfaCode = !string.IsNullOrWhiteSpace(mfaCode);
        try
        {
            var login = await api.LoginAsync(username, password, hasMfaCode ? mfaCode!.Trim() : null, cancellationToken).ConfigureAwait(false);
            if (login.RequiresMfa == true)
            {
                return new SignInOutcome.MfaRequired(hasMfaCode ? "That verification code wasn't accepted. Enter the current code." : null);
            }
        }
        catch (ApiException ex)
        {
            return new SignInOutcome.Failed(ex.StatusCode switch
            {
                HttpStatusCode.Unauthorized when hasMfaCode => "The verification code wasn't accepted, or the password is wrong. Try again.",
                HttpStatusCode.Unauthorized => "The username or password is incorrect.",
                HttpStatusCode.Forbidden =>
                    "Dockhand doesn't allow this account to sign in with a password" + Detail(ex.ApiMessage) + ". Use an API token instead.",
                HttpStatusCode.TooManyRequests => "Dockhand is limiting sign-in attempts from this server. Wait a few minutes and try again.",
                _ => $"Dockhand refused the sign-in (HTTP {(int)ex.StatusCode}{Detail(ex.ApiMessage, ": ")}).",
            });
        }
        catch (DockhandException ex)
        {
            logger.LogWarning("Dockhand sign-in failed: {Message}", ex.Message);
            return new SignInOutcome.Failed("Dockhand couldn't be reached. Try again in a moment.");
        }

        try
        {
            var session = await api.GetSessionAsync(cancellationToken).ConfigureAwait(false);
            var user = session.User;

            if (user is not null)
            {
                await DeleteEndedTokensAsync(api, user.Id, cancellationToken).ConfigureAwait(false);
            }

            var now = time.GetUtcNow();
            var lifetime = settings.Value.TokenLifetimeDays;
            DateTimeOffset? expiresAt = lifetime > 0 ? now.AddDays(lifetime) : null;
            var tokenName = TokenName(client.Name, now);

            CreatedToken created;
            try
            {
                created = await api.CreateTokenAsync(tokenName, expiresAt, password, cancellationToken).ConfigureAwait(false);
            }
            catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.BadRequest)
            {
                return new SignInOutcome.Failed(
                    "Dockhand wouldn't create an API token for this connection" + Detail(ex.ApiMessage, ": ")
                    + ". Each user can have at most 25 tokens: delete unused ones in Dockhand under your profile, then try again.");
            }

            var credential = await credentials.CreateAsync(new NewCredential
            {
                Kind = CredentialKind.Password,
                Token = created.Token,
                DisplayName = DisplayName(user, username),
                DockhandUserId = user?.Id,
                Username = user?.Username ?? username,
                Email = user?.Email,
                IsAdmin = user?.IsAdmin,
                DockhandTokenId = created.Id,
                DockhandTokenName = tokenName,
                TokenExpiresAt = expiresAt?.UtcDateTime,
                ClientId = client.ClientId,
                ClientName = client.Name,
            }, cancellationToken).ConfigureAwait(false);

            logger.LogInformation("{Username} connected {ClientName} with a new Dockhand token {TokenId}",
                credential.Username, client.Name, created.Id);
            return new SignInOutcome.Succeeded(credential);
        }
        catch (DockhandException ex)
        {
            logger.LogWarning("Creating a Dockhand token for {Username} failed: {Message}", username, ex.Message);
            return new SignInOutcome.Failed("Signed in, but Dockhand couldn't create an API token for this connection. Try again.");
        }
        finally
        {
            await LogoutQuietlyAsync(api).ConfigureAwait(false);
        }
    }

    public async Task<SignInOutcome> TokenAsync(string token, SignInClient client, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        token = token.Trim();
        if (!TokenFormat.IsValid(token))
        {
            return new SignInOutcome.Failed("That isn't a Dockhand API token. Tokens start with dh_ (Dockhand → your profile → API tokens).");
        }

        if (!throttle.TokenSignInOpen)
        {
            return new SignInOutcome.Failed("Several API tokens were rejected recently, so token sign-in is paused for a few minutes to keep Dockhand from blocking this server. Try again later.");
        }

        if (await RequireAuthEnabledAsync(cancellationToken).ConfigureAwait(false) is { } refusal)
        {
            return refusal;
        }

        try
        {
            // Dockhand's session routes ignore Bearer tokens, so an authenticated call is the only proof.
            await connection.Create(token).GetEnvironmentsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            throttle.RecordTokenFailure();
            return new SignInOutcome.Failed("Dockhand doesn't accept this token. It may have been deleted or have expired.");
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
        {
            return new SignInOutcome.Failed("Dockhand is limiting token attempts from this server. Wait a few minutes and try again.");
        }
        catch (DockhandException ex)
        {
            logger.LogWarning("Checking a pasted token failed: {Message}", ex.Message);
            return new SignInOutcome.Failed("Dockhand couldn't be reached. Try again in a moment.");
        }

        var credential = await credentials.CreateAsync(new NewCredential
        {
            Kind = CredentialKind.ApiToken,
            Token = token,
            DisplayName = $"API token {SecretRedactor.Mask(token)}",
            ClientId = client.ClientId,
            ClientName = client.Name,
        }, cancellationToken).ConfigureAwait(false);

        logger.LogInformation("{ClientName} connected with a pasted Dockhand token {TokenHint}", client.Name, credential.TokenHint);
        return new SignInOutcome.Succeeded(credential);
    }

    /// <summary>
    /// Deletes the Dockhand tokens of this user's ended connections. Dockhand only lets a session delete tokens, so
    /// this happens while the user signs in again; until then an ended connection's token simply goes unused.
    /// </summary>
    private async Task DeleteEndedTokensAsync(IDockhandApi api, int userId, CancellationToken cancellationToken)
    {
        var ended = await credentials.TokensToDeleteAsync(userId, cancellationToken).ConfigureAwait(false);
        if (ended.Count == 0)
        {
            return;
        }

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(CleanupBudget);
        try
        {
            var existing = (await api.GetTokensAsync(budget.Token).ConfigureAwait(false)).Select(t => t.Id).ToHashSet();
            foreach (var credential in ended)
            {
                if (existing.Contains(credential.DockhandTokenId!.Value))
                {
                    await api.RevokeTokenAsync(credential.DockhandTokenId.Value, budget.Token).ConfigureAwait(false);
                }

                await credentials.MarkTokenDeletedAsync(credential.Id, cancellationToken).ConfigureAwait(false);
            }

            logger.LogInformation("Deleted {Count} Dockhand token(s) of ended connections of user {UserId}", ended.Count, userId);
        }
        catch (Exception ex) when (ex is DockhandException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            // Best effort: the sign-in goes on, and the next one tries again.
            logger.LogWarning("Deleting Dockhand tokens of ended connections of user {UserId} failed: {Message}", userId, ex.Message);
        }
    }

    private async Task<SignInOutcome?> RequireAuthEnabledAsync(CancellationToken cancellationToken) =>
        await authStatus.IsEnabledAsync(cancellationToken).ConfigureAwait(false) switch
        {
            false => new SignInOutcome.Failed(DockhandAuthStatus.DisabledMessage),
            null => new SignInOutcome.Failed("Dockhand couldn't be reached. Try again in a moment."),
            true => null,
        };

    private async Task LogoutQuietlyAsync(IDockhandApi api)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await api.LogoutAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DockhandException or OperationCanceledException)
        {
            logger.LogDebug("Logging out of Dockhand after creating a token failed: {Message}", ex.Message);
        }
    }

    /// <summary>What the user sees in Dockhand's token list, e.g. "MCP: Claude (2026-12-20)".</summary>
    internal static string TokenName(string clientName, DateTimeOffset now)
    {
        var date = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var name = clientName.Length > 40 ? clientName[..40] : clientName;
        return $"MCP: {name} ({date})";
    }

    private static string DisplayName(SessionUser? user, string username) =>
        user is null ? username
        : !string.IsNullOrWhiteSpace(user.DisplayName) ? $"{user.DisplayName} ({user.Username})"
        : user.Username;

    private static string Detail(string? apiMessage, string separator = " (") =>
        string.IsNullOrWhiteSpace(apiMessage) ? "" : separator == " (" ? $" ({apiMessage.Trim().TrimEnd('.')})" : separator + apiMessage.Trim().TrimEnd('.');
}
