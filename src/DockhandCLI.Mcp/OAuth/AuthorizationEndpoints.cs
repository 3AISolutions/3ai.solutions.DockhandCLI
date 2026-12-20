using System.Collections.Immutable;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using DockhandCLI.Mcp.Data;
using DockhandCLI.Mcp.Dockhand;
using DockhandCLI.Mcp.Options;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.Abstractions;
using OpenIddict.Server.AspNetCore;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace DockhandCLI.Mcp.OAuth;

/// <summary>
/// The OAuth endpoints this app handles itself: the passthrough handlers behind OpenIddict's authorization and token
/// endpoints, and the connect page's sign-in form.
/// </summary>
/// <remarks>
/// <para>
/// An authorization request shows the connect page: who is asking, and a Dockhand sign-in. Signing in there is the
/// consent. The form posts to <c>/connect/signin</c>, which signs in to Dockhand, stores the connection's credential
/// and sends the browser back to <c>/connect/authorize</c> with a ticket cookie; OpenIddict validates the request
/// again and the code is issued with the credential's id as the subject.
/// </para>
/// <para>
/// There is no session on this server: every connection signs in to Dockhand, and every connection gets its own
/// Dockhand token, so disconnecting one app never affects another.
/// </para>
/// </remarks>
public static class AuthorizationEndpoints
{
    public static void MapOAuthEndpoints(this WebApplication app)
    {
        // A plain authorization request may arrive as GET or POST, from the client, without antiforgery.
        app.MapMethods("/" + OAuthUris.AuthorizationEndpoint, [HttpMethods.Get, HttpMethods.Post], AuthorizeAsync)
            .DisableAntiforgery()
            .AllowAnonymous();

        // Antiforgery is checked by hand, to answer with the page rather than a bare 400.
        app.MapPost("/" + OAuthUris.SignInEndpoint, SignInAsync)
            .DisableAntiforgery()
            .AllowAnonymous();

        app.MapPost("/" + OAuthUris.TokenEndpoint, ExchangeAsync)
            .DisableAntiforgery()
            .AllowAnonymous();

        app.MapGet(ConnectPage.StylesheetPath, (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "public, max-age=3600";
            return Results.Text(ConnectPage.Stylesheet, "text/css; charset=utf-8");
        }).AllowAnonymous();
    }

    private static async Task<IResult> AuthorizeAsync(
        HttpContext context,
        IAntiforgery antiforgery,
        IOpenIddictApplicationManager applicationManager,
        IOpenIddictAuthorizationManager authorizationManager,
        CredentialStore credentials,
        ConnectTickets tickets,
        DockhandConnection dockhand,
        IOptions<AppSettings> appSettings,
        IOptions<DockhandSettings> dockhandSettings,
        IOptions<SignInSettings> signInSettings,
        ILogger<OAuthResponseLogger> logger)
    {
        // Errors OpenIddict can't send back to the client (an unknown client or an unregistered redirect URI) are
        // passed through so the user gets a page, never a redirect.
        if (context.GetOpenIddictServerResponse() is { Error.Length: > 0 } errorResponse)
        {
            logger.LogWarning("OAuth authorization request from {ClientId} was rejected on the error page: {Error} ({ErrorDescription}). Redirect URI {RedirectUri}",
                context.GetOpenIddictServerRequest()?.ClientId, errorResponse.Error, errorResponse.ErrorDescription,
                context.GetOpenIddictServerRequest()?.RedirectUri);
            return ConnectPage.Error(errorResponse.Error, errorResponse.ErrorDescription);
        }

        var request = context.GetOpenIddictServerRequest()
            ?? throw new InvalidOperationException("The OpenIddict authorization request is missing.");

        // Every connection signs in to Dockhand, so a silent request can never succeed.
        if (request.HasPromptValue(PromptValues.None))
        {
            return Forbid(Errors.LoginRequired, "The user must sign in to Dockhand.");
        }

        var application = await applicationManager.FindByClientIdAsync(request.ClientId!, context.RequestAborted)
            ?? throw new InvalidOperationException("The client application was validated but can't be found.");

        var parameters = RequestParameters(request).ToList();

        if (tickets.Take(context, request) is { } ticket)
        {
            // This request was started by the connect page's form: answer by meta refresh (see ConsentRedirectHandler).
            context.Items[ConsentRedirectHandler.UseMetaRefreshKey] = true;

            if (ticket.Denied)
            {
                return Forbid(Errors.AccessDenied, "The user denied the authorization request.");
            }

            if (ticket.CredentialId is { } credentialId
                && await credentials.GetActiveAsync(credentialId, context.RequestAborted) is { } credential)
            {
                var scopes = GrantedScopes(request);
                var identity = CreateIdentity(credential.Id, credential.DisplayName);
                identity.SetScopes(scopes);
                identity.SetResources(OAuthUris.McpResource(appSettings.Value.PublicBaseUrl));

                var applicationId = await applicationManager.GetIdAsync(application, context.RequestAborted);
                var authorization = await authorizationManager.CreateAsync(
                    identity, credential.Id, applicationId!, AuthorizationTypes.Permanent, [.. scopes], context.RequestAborted);
                var authorizationId = await authorizationManager.GetIdAsync(authorization, context.RequestAborted);
                identity.SetAuthorizationId(authorizationId);
                await credentials.AttachAuthorizationAsync(credential.Id, authorizationId!, context.RequestAborted);

                return Results.SignIn(new ClaimsPrincipal(identity), authenticationScheme: OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
            }

            context.Items.Remove(ConsentRedirectHandler.UseMetaRefreshKey);
        }

        var model = await CreatePageModelAsync(
            context, request.RedirectUri!, application, applicationManager, antiforgery, dockhand, dockhandSettings.Value, signInSettings.Value, parameters);
        return ConnectPage.Render(model);
    }

    /// <summary>The connect page's form: sign in to Dockhand (password, MFA code or API token), or deny.</summary>
    private static async Task<IResult> SignInAsync(
        HttpContext context,
        IAntiforgery antiforgery,
        IOpenIddictApplicationManager applicationManager,
        DockhandSignIn signIn,
        SignInThrottle throttle,
        ConnectTickets tickets,
        DockhandConnection dockhand,
        IDataProtectionProvider dataProtection,
        IOptions<DockhandSettings> dockhandSettings,
        IOptions<SignInSettings> signInSettings,
        TimeProvider time,
        ILogger<OAuthResponseLogger> logger)
    {
        if (!context.Request.HasFormContentType)
        {
            return ConnectPage.Error(Errors.InvalidRequest, "The sign-in form was not posted.");
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        if (!await antiforgery.IsRequestValidAsync(context))
        {
            return ConnectPage.Error(Errors.InvalidRequest, "The sign-in form expired or was posted from another site. Start the connection again from the app.");
        }

        var parameters = form
            .Where(field => !ConnectPage.OwnFields.Contains(field.Key) && !field.Key.StartsWith("__", StringComparison.Ordinal))
            .SelectMany(field => field.Value.Where(value => value is not null).Select(value => new KeyValuePair<string, string>(field.Key, value!)))
            .ToList();

        // The page only shows what the client registered; OpenIddict validates the whole request again afterwards.
        var clientId = Single(parameters, Parameters.ClientId);
        var redirectUri = Single(parameters, Parameters.RedirectUri);
        var application = clientId is null ? null : await applicationManager.FindByClientIdAsync(clientId, context.RequestAborted);
        if (application is null || redirectUri is null
            || !await applicationManager.ValidateRedirectUriAsync(application, redirectUri, context.RequestAborted))
        {
            return ConnectPage.Error(Errors.InvalidRequest, "The sign-in form doesn't belong to a valid authorization request.");
        }

        var backToAuthorize = QueryHelpers.AddQueryString(
            context.Request.PathBase + "/" + OAuthUris.AuthorizationEndpoint, parameters.Select(p => new KeyValuePair<string, string?>(p.Key, p.Value)));
        var clientName = await applicationManager.GetDisplayNameAsync(application, context.RequestAborted) ?? clientId!;
        var client = new SignInClient(clientId!, clientName);
        var mfaProtector = dataProtection.CreateProtector("DockhandCLI.Mcp.MfaState.v1").ToTimeLimitedDataProtector();

        async Task<IResult> PageAsync(Func<ConnectPageModel, ConnectPageModel> adjust, int status = StatusCodes.Status200OK) =>
            ConnectPage.Render(adjust(await CreatePageModelAsync(
                context, redirectUri, application, applicationManager, antiforgery, dockhand, dockhandSettings.Value, signInSettings.Value, parameters)), status);

        var decision = form[ConnectPage.DecisionField].ToString();
        switch (decision)
        {
            case ConnectPage.DecisionDeny:
                tickets.Issue(context, parameters, credentialId: null, denied: true);
                return Results.Redirect(backToAuthorize, permanent: false, preserveMethod: false);

            case ConnectPage.DecisionPassword:
            {
                string username;
                string password;
                string? mfaCode = null;
                var mfaState = form[ConnectPage.MfaStateField].ToString();
                if (mfaState.Length > 0)
                {
                    if (ReadMfaState(mfaProtector, mfaState, clientId!) is not { } state)
                    {
                        return await PageAsync(m => m with { Error = "The sign-in took too long. Enter your username and password again." });
                    }

                    (username, password) = state;
                    mfaCode = form[ConnectPage.MfaCodeField].ToString();
                }
                else
                {
                    username = form[ConnectPage.UsernameField].ToString();
                    password = form[ConnectPage.PasswordField].ToString();
                }

                if (!throttle.TryAttempt(ClientIp(context)))
                {
                    return await PageAsync(m => m with { Username = username, Error = TooManyAttempts }, StatusCodes.Status429TooManyRequests);
                }

                var outcome = await signIn.PasswordAsync(username, password, mfaCode, client, context.RequestAborted);
                switch (outcome)
                {
                    case SignInOutcome.Succeeded succeeded:
                        tickets.Issue(context, parameters, succeeded.Credential.Id, denied: false);
                        return Results.Redirect(backToAuthorize, permanent: false, preserveMethod: false);

                    case SignInOutcome.MfaRequired mfa:
                        var protectedState = mfaProtector.Protect(
                            JsonSerializer.Serialize(new MfaState(username, password, clientId!)), time.GetUtcNow().AddMinutes(5));
                        return await PageAsync(m => m with
                        {
                            Mode = ConnectPageMode.Mfa,
                            Username = username,
                            MfaState = protectedState,
                            Error = mfa.Message,
                        });

                    case SignInOutcome.Failed failed:
                        logger.LogInformation("Dockhand sign-in for {ClientName} failed: {Reason}", clientName, failed.Message);
                        return await PageAsync(m => m with { Username = username, Error = failed.Message });
                }

                break;
            }

            case ConnectPage.DecisionToken when signInSettings.Value.AllowTokenSignIn:
            {
                if (!throttle.TryAttempt(ClientIp(context)))
                {
                    return await PageAsync(m => m with { TokenSelected = true, Error = TooManyAttempts }, StatusCodes.Status429TooManyRequests);
                }

                var outcome = await signIn.TokenAsync(form[ConnectPage.TokenField].ToString(), client, context.RequestAborted);
                if (outcome is SignInOutcome.Succeeded succeeded)
                {
                    tickets.Issue(context, parameters, succeeded.Credential.Id, denied: false);
                    return Results.Redirect(backToAuthorize, permanent: false, preserveMethod: false);
                }

                var message = (outcome as SignInOutcome.Failed)?.Message ?? "The token sign-in failed.";
                logger.LogInformation("Dockhand token sign-in for {ClientName} failed: {Reason}", clientName, message);
                return await PageAsync(m => m with { TokenSelected = true, Error = message });
            }
        }

        return ConnectPage.Error(Errors.InvalidRequest, "The sign-in form was not recognized.");
    }

    private static async Task<IResult> ExchangeAsync(HttpContext context, CredentialStore credentials)
    {
        var request = context.GetOpenIddictServerRequest()
            ?? throw new InvalidOperationException("The OpenIddict token request is missing.");

        if (!request.IsAuthorizationCodeGrantType() && !request.IsRefreshTokenGrantType())
        {
            throw new InvalidOperationException("Only the authorization code and refresh token grants are enabled.");
        }

        // The principal stored in the code or refresh token. The credential is reloaded every time, so a connection
        // that was ended (disconnected, rejected by Dockhand, token expired) stops getting tokens.
        var result = await context.AuthenticateAsync(OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
        var credentialId = result.Principal?.GetClaim(Claims.Subject);
        var credential = credentialId is null ? null : await credentials.GetActiveAsync(credentialId, context.RequestAborted);
        if (credential is null)
        {
            return Forbid(Errors.InvalidGrant, "The connection has ended. Sign in to Dockhand again.");
        }

        var identity = new ClaimsIdentity(result.Principal!.Claims, TokenValidationParameters.DefaultAuthenticationType, Claims.Name, Claims.Role);
        identity.SetClaim(Claims.Name, credential.DisplayName);
        identity.SetDestinations(_ => [Destinations.AccessToken]);

        return Results.SignIn(new ClaimsPrincipal(identity), authenticationScheme: OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
    }

    /// <summary>
    /// Only <c>mcp</c> (if asked for) and always <c>offline_access</c>, so every client gets a refresh token. A request
    /// that names no scope at all gets <c>mcp</c>: that is the only thing a client can be granted, and MCP clients
    /// that skip the scope parameter would otherwise end up with a useless token.
    /// </summary>
    internal static string[] GrantedScopes(OpenIddictRequest request)
    {
        var requested = request.GetScopes();
        var mcp = requested.IsEmpty || requested.Contains(OAuthUris.McpScope);
        return mcp ? [OAuthUris.McpScope, Scopes.OfflineAccess] : [Scopes.OfflineAccess];
    }

    /// <summary>The request's OAuth parameters as name/value pairs (repeated names, e.g. resource, kept), minus the page's own fields.</summary>
    internal static IEnumerable<KeyValuePair<string, string>> RequestParameters(OpenIddictRequest request)
    {
        foreach (var (name, parameter) in request.GetParameters())
        {
            if (ConnectPage.OwnFields.Contains(name) || name.StartsWith("__", StringComparison.Ordinal))
            {
                continue;
            }

            if ((ImmutableArray<string?>?)parameter is not { } values)
            {
                continue;
            }

            foreach (var value in values)
            {
                if (value is not null)
                {
                    yield return new(name, value);
                }
            }
        }
    }

    private const string TooManyAttempts = "Too many sign-in attempts from your network. Wait a few minutes and try again.";

    private static ClaimsIdentity CreateIdentity(string credentialId, string displayName)
    {
        var identity = new ClaimsIdentity(TokenValidationParameters.DefaultAuthenticationType, Claims.Name, Claims.Role);
        identity.SetClaim(Claims.Subject, credentialId)
            .SetClaim(Claims.Name, displayName);
        identity.SetDestinations(_ => [Destinations.AccessToken]);
        return identity;
    }

    private static async Task<ConnectPageModel> CreatePageModelAsync(
        HttpContext context,
        string redirectUri,
        object application,
        IOpenIddictApplicationManager applicationManager,
        IAntiforgery antiforgery,
        DockhandConnection dockhand,
        DockhandSettings dockhandSettings,
        SignInSettings signInSettings,
        IReadOnlyList<KeyValuePair<string, string>> parameters)
    {
        var (trust, verifiedHost) = await OAuthClientProperties.GetTrustAsync(applicationManager, application, context.RequestAborted);
        var redirectUris = await applicationManager.GetRedirectUrisAsync(application, context.RequestAborted);
        var tokens = antiforgery.GetAndStoreTokens(context);

        return new ConnectPageModel
        {
            ClientName = await applicationManager.GetDisplayNameAsync(application, context.RequestAborted)
                ?? await applicationManager.GetClientIdAsync(application, context.RequestAborted) ?? "An app",
            Trust = trust,
            VerifiedHost = verifiedHost,
            RedirectHost = new Uri(redirectUri).Authority,
            LoopbackOnly = redirectUris.Length > 0 && redirectUris.All(OAuthRedirectUris.IsLoopback),
            DockhandName = dockhand.DisplayName,
            DockhandUrl = dockhand.Endpoint.BaseUrl,
            TokenLifetimeDays = dockhandSettings.TokenLifetimeDays,
            AllowTokenSignIn = signInSettings.AllowTokenSignIn,
            AntiforgeryFieldName = tokens.FormFieldName,
            AntiforgeryToken = tokens.RequestToken!,
            Parameters = parameters,
        };
    }

    private static (string Username, string Password)? ReadMfaState(ITimeLimitedDataProtector protector, string value, string clientId)
    {
        try
        {
            var state = JsonSerializer.Deserialize<MfaState>(protector.Unprotect(value));
            return state is not null && state.ClientId == clientId ? (state.Username, state.Password) : null;
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            return null;
        }
    }

    private static string? Single(IReadOnlyList<KeyValuePair<string, string>> parameters, string name)
    {
        var values = parameters.Where(p => p.Key == name).Select(p => p.Value).ToList();
        return values.Count == 1 ? values[0] : null;
    }

    /// <summary>The caller's address; behind the reverse proxy, the forwarded one (ASPNETCORE_FORWARDEDHEADERS_ENABLED).</summary>
    private static string ClientIp(HttpContext context) => context.Connection.RemoteIpAddress?.ToString() ?? "unknown";

    private static IResult Forbid(string error, string description) =>
        Results.Forbid(
            new AuthenticationProperties(new Dictionary<string, string?>
            {
                [OpenIddictServerAspNetCoreConstants.Properties.Error] = error,
                [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] = description,
            }),
            [OpenIddictServerAspNetCoreDefaults.AuthenticationScheme]);

    /// <summary>The password between the password step and the MFA step: encrypted, bound to the client, valid for 5 minutes.</summary>
    private sealed record MfaState(string Username, string Password, string ClientId);
}
