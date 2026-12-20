using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace DockhandCLI.Mcp.Data;

/// <summary>
/// Every hour: ends connections that are over (the app disconnected or stopped refreshing, the sign-in was never
/// completed, or the Dockhand token expired), deletes old records, and prunes OpenIddict's expired and revoked
/// entries. Ended connections' Dockhand tokens are deleted the next time their user signs in with a password:
/// Dockhand only lets a session delete tokens.
/// </summary>
public sealed class HousekeepingService(IServiceScopeFactory scopeFactory, TimeProvider time, ILogger<HousekeepingService> logger)
    : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    /// <summary>A credential whose sign-in never reached the authorization endpoint is abandoned after this.</summary>
    public static readonly TimeSpan PendingTimeout = TimeSpan.FromHours(1);

    /// <summary>Invalid OAuth entries and ended connections are kept this long, so recent ones stay visible when investigating.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(14);

    /// <summary>Ended connections waiting for their Dockhand token to be deleted are dropped after this anyway.</summary>
    public static readonly TimeSpan MaxRetention = TimeSpan.FromDays(180);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, time);
        do
        {
            try
            {
                await RunAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Housekeeping failed; retrying at the next interval");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<McpDbContext>();
        var store = services.GetRequiredService<CredentialStore>();
        var authorizations = services.GetRequiredService<IOpenIddictAuthorizationManager>();
        var tokens = services.GetRequiredService<IOpenIddictTokenManager>();
        var now = time.GetUtcNow();
        var utcNow = now.UtcDateTime;

        var active = await db.Credentials.AsNoTracking().Where(c => c.RevokedAt == null).ToListAsync(cancellationToken).ConfigureAwait(false);
        var ended = 0;
        foreach (var credential in active)
        {
            var reason = await EndReasonAsync(credential, authorizations, tokens, now, cancellationToken).ConfigureAwait(false);
            if (reason is not null)
            {
                await store.RevokeAsync(credential.Id, reason, cancellationToken).ConfigureAwait(false);
                ended++;
            }
        }

        var cutoff = utcNow - Retention;
        var maxCutoff = utcNow - MaxRetention;
        var deleted = await db.Credentials
            .Where(c => c.RevokedAt != null
                && (c.RevokedAt < maxCutoff
                    || (c.RevokedAt < cutoff
                        && (c.Kind == CredentialKind.ApiToken || c.DockhandTokenId == null || c.TokenDeletedAt != null
                            || (c.TokenExpiresAt != null && c.TokenExpiresAt < utcNow)))))
            .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);

        var prunedTokens = await tokens.PruneAsync(now - Retention, cancellationToken).ConfigureAwait(false);
        var prunedAuthorizations = await authorizations.PruneAsync(now - Retention, cancellationToken).ConfigureAwait(false);

        if (ended + deleted + prunedTokens + prunedAuthorizations > 0)
        {
            logger.LogInformation(
                "Housekeeping ended {Ended} connection(s), deleted {Deleted} old connection record(s), pruned {Tokens} OAuth token(s) and {Authorizations} authorization(s)",
                ended, deleted, prunedTokens, prunedAuthorizations);
        }
    }

    private static async Task<string?> EndReasonAsync(
        DockhandCredential credential,
        IOpenIddictAuthorizationManager authorizations,
        IOpenIddictTokenManager tokens,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (credential.TokenExpiresAt is { } expires && expires <= now.UtcDateTime)
        {
            return "Its Dockhand token expired.";
        }

        if (credential.AuthorizationId is not { } authorizationId)
        {
            return credential.CreatedAt < now.UtcDateTime - PendingTimeout ? "The sign-in was never completed." : null;
        }

        var authorization = await authorizations.FindByIdAsync(authorizationId, cancellationToken).ConfigureAwait(false);
        if (authorization is null || !await authorizations.HasStatusAsync(authorization, Statuses.Valid, cancellationToken).ConfigureAwait(false))
        {
            return "The app disconnected.";
        }

        // Alive while any of its codes or tokens is still usable: once the refresh token is revoked by the app or
        // expires unused, nothing can ever be issued under this authorization again.
        await foreach (var token in tokens.FindByAuthorizationIdAsync(authorizationId, cancellationToken).ConfigureAwait(false))
        {
            if (await tokens.HasStatusAsync(token, Statuses.Valid, cancellationToken).ConfigureAwait(false)
                && await tokens.GetExpirationDateAsync(token, cancellationToken).ConfigureAwait(false) is { } expiration
                && expiration > now)
            {
                return null;
            }
        }

        return "The app disconnected or stopped using the connection.";
    }
}
