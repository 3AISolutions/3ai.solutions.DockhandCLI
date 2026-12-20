namespace DockhandCLI.Mcp.OAuth;

/// <summary>
/// The OAuth issuer and MCP resource identifiers, derived from App:PublicBaseUrl and nothing else.
/// </summary>
/// <remarks>
/// MCP clients compare these strings byte for byte: the authorization server metadata
/// <c>issuer</c>, the <c>iss</c> authorization response parameter, the token <c>iss</c> claim and the
/// protected resource metadata's <c>authorization_servers</c> must all be the same string, so every
/// place that emits one of them goes through here. The issuer always ends in a slash (that is how
/// <see cref="Uri.AbsoluteUri"/> renders an origin, and OpenIddict emits the issuer that way); the
/// resource never does.
/// </remarks>
public static class OAuthUris
{
    public const string AuthorizationEndpoint = "connect/authorize";
    public const string TokenEndpoint = "connect/token";
    public const string RevocationEndpoint = "connect/revoke";

    /// <summary>Where the connect page posts: handled by this app, never by OpenIddict, so credentials don't pass through its request logging.</summary>
    public const string SignInEndpoint = "connect/signin";

    /// <summary>The single scope an MCP client needs: use the app's MCP tools as the signed-in user.</summary>
    public const string McpScope = "mcp";

    public static Uri Issuer(string publicBaseUrl) => new(publicBaseUrl.TrimEnd('/') + "/", UriKind.Absolute);

    /// <summary>The canonical MCP resource (RFC 8707 resource indicator and token audience).</summary>
    public static string McpResource(string publicBaseUrl) => publicBaseUrl.TrimEnd('/') + "/mcp";

    /// <summary>
    /// Both spellings of the MCP resource. SDKs normalise the trailing slash differently, so a
    /// <c>resource</c> parameter with either form is accepted; tokens are always issued for the canonical one.
    /// </summary>
    public static Uri[] McpResourceVariants(string publicBaseUrl) =>
        [new(McpResource(publicBaseUrl)), new(McpResource(publicBaseUrl) + "/")];
}

/// <summary>The OAuth and MCP paths, which speak JSON to clients rather than HTML to people.</summary>
public static class ProtocolPaths
{
    public static bool IsProtocolRequest(PathString path) =>
        path.StartsWithSegments("/connect")
        || path.StartsWithSegments("/.well-known")
        || path.StartsWithSegments("/mcp");
}
