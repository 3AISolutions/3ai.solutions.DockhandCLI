using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace DockhandCLI.Mcp.OAuth;

public static class OAuthClientPermissions
{
    /// <summary>
    /// What every client this server registers may do: the code flow with PKCE, refresh, revoke, and
    /// the mcp and offline_access scopes. Nothing else exists to grant.
    /// </summary>
    public static void AddPublicClientPermissions(OpenIddictApplicationDescriptor descriptor)
    {
        descriptor.Permissions.UnionWith(
        [
            Permissions.Endpoints.Authorization,
            Permissions.Endpoints.Token,
            Permissions.Endpoints.Revocation,
            Permissions.GrantTypes.AuthorizationCode,
            Permissions.GrantTypes.RefreshToken,
            Permissions.ResponseTypes.Code,
            Permissions.Prefixes.Scope + OAuthUris.McpScope,
            Permissions.Prefixes.Scope + Scopes.OfflineAccess
        ]);
        descriptor.Requirements.Add(Requirements.Features.ProofKeyForCodeExchange);
    }
}

public static class OAuthRedirectUris
{
    /// <summary>
    /// The redirect URIs a metadata-document client may use: https, or plain http only on a loopback
    /// address (a native app's local listener). No custom schemes, fragments or wildcards.
    /// </summary>
    public static bool IsAcceptable(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && string.IsNullOrEmpty(uri.Fragment)
        && !value!.Contains('#')
        && !value.Contains('*')
        && string.IsNullOrEmpty(uri.UserInfo)
        && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback));

    public static bool IsLoopback(string uri) => Uri.TryCreate(uri, UriKind.Absolute, out var parsed) && parsed.IsLoopback;
}
