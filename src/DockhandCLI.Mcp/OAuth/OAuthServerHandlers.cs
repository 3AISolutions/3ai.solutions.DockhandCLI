using Microsoft.AspNetCore;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using DockhandCLI.Mcp.Options;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using OpenIddict.Server.AspNetCore;
using System.Text.Encodings.Web;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace DockhandCLI.Mcp.OAuth;

/// <summary>
/// Shapes the authorization server metadata for MCP clients. Runs after all of OpenIddict's own
/// discovery handlers, so it has the last word.
/// </summary>
public sealed class DiscoveryMetadataHandler : IOpenIddictServerHandler<HandleConfigurationRequestContext>
{
    public const string CimdSupportedMetadata = "client_id_metadata_document_supported";

    public static OpenIddictServerHandlerDescriptor Descriptor { get; }
        = OpenIddictServerHandlerDescriptor.CreateBuilder<HandleConfigurationRequestContext>()
            .UseSingletonHandler<DiscoveryMetadataHandler>()
            .SetOrder(OpenIddictServerHandlers.Discovery.AttachAdditionalMetadata.Descriptor.Order + 1_000)
            .SetType(OpenIddictServerHandlerType.Custom)
            .Build();

    // Identity scopes are accepted in requests (so a client that asks for them isn't rejected) but
    // never granted, so they aren't advertised either.
    private static readonly string[] HiddenScopes = [Scopes.OpenId, Scopes.Profile, Scopes.Email];

    private readonly IOptionsMonitor<OAuthSettings> _settings;

    public DiscoveryMetadataHandler(IOptionsMonitor<OAuthSettings> settings)
    {
        _settings = settings;
    }

    public ValueTask HandleAsync(HandleConfigurationRequestContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        // OpenIddict builds endpoint URLs from the request's Host header; rebase them on the
        // configured issuer so a spoofed Host can't redirect a client elsewhere.
        var issuer = context.Issuer!;
        var options = context.Options;
        context.AuthorizationEndpoint = Rebase(issuer, options.AuthorizationEndpointUris);
        context.TokenEndpoint = Rebase(issuer, options.TokenEndpointUris);
        context.RevocationEndpoint = Rebase(issuer, options.RevocationEndpointUris);
        context.JsonWebKeySetEndpoint = Rebase(issuer, options.JsonWebKeySetEndpointUris);

        // Every client is public and proves possession with PKCE. Claude only uses Client ID
        // Metadata Documents when "none" is listed here.
        context.TokenEndpointAuthenticationMethods.Clear();
        context.TokenEndpointAuthenticationMethods.Add(ClientAuthenticationMethods.None);
        context.RevocationEndpointAuthenticationMethods.Clear();
        context.RevocationEndpointAuthenticationMethods.Add(ClientAuthenticationMethods.None);

        context.Scopes.ExceptWith(HiddenScopes);

        // Claude uses Client ID Metadata Documents only when this is true and "none" is listed above.
        if (_settings.CurrentValue.Cimd.Enabled)
            context.Metadata[CimdSupportedMetadata] = true;

        // OpenIddict already returns "iss"; MCP clients rely on it, so pin it.
        context.Metadata[Metadata.AuthorizationResponseIssParameterSupported] = true;

        return ValueTask.CompletedTask;
    }

    private static Uri? Rebase(Uri issuer, IReadOnlyList<Uri> endpoints) =>
        endpoints.FirstOrDefault() is { } endpoint
            ? new Uri(issuer, endpoint.IsAbsoluteUri ? endpoint.PathAndQuery.TrimStart('/') : endpoint.OriginalString)
            : null;
}

/// <summary>
/// Sends the answer to a sign-in decision back to the client from a small page that navigates on
/// with a meta refresh, instead of a 302. Chromium applies the connect page's CSP form-action to
/// every redirect that follows the form post (POST /connect/signin → /connect/authorize → client), and some client callbacks redirect on to hosts nobody
/// can list in advance (Cursor: www.cursor.com → cursor.com → the agent's own callback), so the
/// browser silently blocked the hand-back and stayed on the consent page. A meta refresh is a new
/// navigation, which form-action doesn't govern. Authorization requests that don't come from the
/// connect page's form keep OpenIddict's plain redirect.
/// </summary>
public sealed class ConsentRedirectHandler : IOpenIddictServerHandler<ApplyAuthorizationResponseContext>
{
    /// <summary>
    /// Set in <see cref="HttpContext.Items"/> by the authorization endpoint when it completes a request the connect
    /// page's form started (POST /connect/signin, then a redirect here): those responses go back by meta refresh.
    /// </summary>
    public const string UseMetaRefreshKey = "DockhandCLI.Mcp.UseMetaRefresh";

    public static OpenIddictServerHandlerDescriptor Descriptor { get; }
        = OpenIddictServerHandlerDescriptor.CreateBuilder<ApplyAuthorizationResponseContext>()
            .UseSingletonHandler<ConsentRedirectHandler>()
            .SetOrder(OpenIddictServerAspNetCoreHandlers.Authentication.ProcessQueryResponse.Descriptor.Order - 1_000)
            .SetType(OpenIddictServerHandlerType.Custom)
            .Build();

    public async ValueTask HandleAsync(ApplyAuthorizationResponseContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var request = context.Transaction.GetHttpRequest();
        if (request is null
            || string.IsNullOrEmpty(context.RedirectUri)
            || context.ResponseMode != ResponseModes.Query
            || !request.HttpContext.Items.ContainsKey(UseMetaRefreshKey))
            return;

        // Built the way OpenIddict's ProcessQueryResponse builds its Location header.
        var location = context.RedirectUri;
        foreach (var (name, parameter) in context.Response.GetParameters())
        {
            foreach (var value in (Microsoft.Extensions.Primitives.StringValues)(OpenIddictParameter?)parameter)
            {
                if (!string.IsNullOrEmpty(value))
                    location = QueryHelpers.AddQueryString(location, name, value);
            }
        }

        var url = HtmlEncoder.Default.Encode(location);
        var response = request.HttpContext.Response;
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = "text/html; charset=utf-8";
        // The page carries the authorization code.
        response.Headers.CacheControl = "no-store";
        response.Headers.Pragma = "no-cache";

        await response.WriteAsync($"""
            <!DOCTYPE html>
            <html lang="en">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <meta http-equiv="refresh" content="0;url={url}">
            <title>Returning to the app</title>
            </head>
            <body style="font-family: system-ui, sans-serif; margin: 2rem;">
            <p>Returning to the app&hellip; <a href="{url}">Continue</a> if nothing happens.</p>
            </body>
            </html>
            """, context.CancellationToken);

        context.HandleRequest();
    }
}

/// <summary>
/// Logs the outcome of every authorization and token response: a rejection as a warning (with
/// OpenIddict's reason, which it only logs at Information), success as Information. Never logs codes
/// or tokens. Errors shown on the error page are logged by <see cref="AuthorizationEndpoints"/>.
/// </summary>
public sealed class OAuthResponseLogger :
    IOpenIddictServerHandler<ApplyAuthorizationResponseContext>,
    IOpenIddictServerHandler<ApplyTokenResponseContext>
{
    public static OpenIddictServerHandlerDescriptor AuthorizationDescriptor { get; }
        = OpenIddictServerHandlerDescriptor.CreateBuilder<ApplyAuthorizationResponseContext>()
            .UseSingletonHandler<OAuthResponseLogger>()
            .SetOrder(int.MinValue + 100_000)
            .SetType(OpenIddictServerHandlerType.Custom)
            .Build();

    public static OpenIddictServerHandlerDescriptor TokenDescriptor { get; }
        = OpenIddictServerHandlerDescriptor.CreateBuilder<ApplyTokenResponseContext>()
            .UseSingletonHandler<OAuthResponseLogger>()
            .SetOrder(int.MinValue + 100_000)
            .SetType(OpenIddictServerHandlerType.Custom)
            .Build();

    private readonly ILogger<OAuthResponseLogger> _logger;

    public OAuthResponseLogger(ILogger<OAuthResponseLogger> logger)
    {
        _logger = logger;
    }

    public ValueTask HandleAsync(ApplyAuthorizationResponseContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!string.IsNullOrEmpty(context.Response.Error))
            _logger.LogWarning("OAuth authorization request from {ClientId} was rejected: {Error} ({ErrorDescription}). Redirect URI {RedirectUri}",
                context.Request?.ClientId, context.Response.Error, context.Response.ErrorDescription, context.Request?.RedirectUri);
        else
            _logger.LogInformation("OAuth authorization code issued to {ClientId}, redirecting to {RedirectUri}",
                context.Request?.ClientId, context.Request?.RedirectUri);

        return ValueTask.CompletedTask;
    }

    public ValueTask HandleAsync(ApplyTokenResponseContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!string.IsNullOrEmpty(context.Response.Error))
            _logger.LogWarning("OAuth token request ({GrantType}) from {ClientId} was rejected: {Error} ({ErrorDescription})",
                context.Request?.GrantType, context.Request?.ClientId, context.Response.Error, context.Response.ErrorDescription);
        else
            _logger.LogInformation("OAuth tokens issued to {ClientId} ({GrantType})",
                context.Request?.ClientId, context.Request?.GrantType);

        return ValueTask.CompletedTask;
    }
}
