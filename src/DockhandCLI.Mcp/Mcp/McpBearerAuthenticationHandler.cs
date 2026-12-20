using System.Text.Encodings.Web;
using DockhandCLI.Mcp.Data;
using DockhandCLI.Mcp.OAuth;
using DockhandCLI.Mcp.Options;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using OpenIddict.Abstractions;
using OpenIddict.Validation.AspNetCore;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace DockhandCLI.Mcp.Mcp;

/// <summary>
/// The only scheme /mcp accepts. It authenticates with OpenIddict's validation (a bearer access token for the MCP
/// resource, in the Authorization header only) and then requires the connection's Dockhand credential to still be
/// active. Challenges follow the MCP authorization spec: 401 with
/// <c>WWW-Authenticate: Bearer resource_metadata="…", scope="mcp"</c>, built from App:PublicBaseUrl rather than the
/// request's Host.
/// </summary>
public sealed class McpBearerAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IOptions<AppSettings> appSettings)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "McpBearer";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var result = await Context.AuthenticateAsync(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme).ConfigureAwait(false);
        if (result.None)
        {
            return AuthenticateResult.NoResult();
        }

        if (!result.Succeeded)
        {
            return AuthenticateResult.Fail(result.Failure ?? new InvalidOperationException("The access token is not valid."));
        }

        // A connection that ended (disconnected, rejected by Dockhand, token expired) stops working right away, not
        // only when its access token expires.
        var credentialId = result.Principal!.GetClaim(Claims.Subject);
        var credentials = Context.RequestServices.GetRequiredService<CredentialStore>();
        if (credentialId is null || await credentials.GetActiveAsync(credentialId, Context.RequestAborted).ConfigureAwait(false) is null)
        {
            return AuthenticateResult.Fail("The connection's Dockhand credential is no longer active.");
        }

        return AuthenticateResult.Success(new AuthenticationTicket(result.Principal, result.Properties, Scheme.Name));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        // A presented but rejected token is invalid_token; no token at all gets no error code (RFC 6750 §3.1).
        var error = Request.Headers.Authorization.Count > 0 ? "error=\"invalid_token\", " : string.Empty;
        Response.Headers.Append(HeaderNames.WWWAuthenticate,
            $"Bearer {error}resource_metadata=\"{ProtectedResourceMetadata.MetadataUrl(appSettings.Value.PublicBaseUrl)}\", scope=\"{OAuthUris.McpScope}\"");
        return Task.CompletedTask;
    }

    protected override Task HandleForbiddenAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status403Forbidden;
        Response.Headers.Append(HeaderNames.WWWAuthenticate,
            $"Bearer error=\"insufficient_scope\", scope=\"{OAuthUris.McpScope}\", resource_metadata=\"{ProtectedResourceMetadata.MetadataUrl(appSettings.Value.PublicBaseUrl)}\"");
        return Task.CompletedTask;
    }
}

/// <summary>RFC 9728 protected resource metadata: tells MCP clients which authorization server issues tokens for /mcp.</summary>
public static class ProtectedResourceMetadata
{
    public const string Path = "/.well-known/oauth-protected-resource";

    public static string MetadataUrl(string publicBaseUrl) =>
        publicBaseUrl.TrimEnd('/') + Path + McpServerSetup.Path;

    public static void MapProtectedResourceMetadata(this WebApplication app)
    {
        app.MapGet(Path + McpServerSetup.Path, Serve).AllowAnonymous();
        app.MapGet(Path, Serve).AllowAnonymous();
    }

    private static IResult Serve(IOptions<AppSettings> appSettings, IOptions<DockhandSettings> dockhand)
    {
        var publicBaseUrl = appSettings.Value.PublicBaseUrl;
        return Results.Json(new Dictionary<string, object>
        {
            // What the user typed as the connector URL: MCP clients compare it with the server URL.
            ["resource"] = OAuthUris.McpResource(publicBaseUrl),
            // Byte-identical to the issuer OpenIddict emits (and the "iss" it returns).
            ["authorization_servers"] = new[] { OAuthUris.Issuer(publicBaseUrl).AbsoluteUri },
            ["scopes_supported"] = new[] { OAuthUris.McpScope },
            ["bearer_methods_supported"] = new[] { "header" },
            ["resource_name"] = $"Dockhand ({dockhand.Value.EffectiveDisplayName})",
        });
    }
}
