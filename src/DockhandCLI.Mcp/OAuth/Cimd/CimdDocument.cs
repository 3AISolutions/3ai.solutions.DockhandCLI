using System.Text;
using System.Text.Json;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace DockhandCLI.Mcp.OAuth.Cimd;

/// <summary>A validated Client ID Metadata Document: only the fields the server acts on.</summary>
public sealed record CimdDocument(string ClientName, IReadOnlyList<string> RedirectUris)
{
    public const int MaxClientNameLength = 100;

    /// <summary>Every redirect is loopback: registered as a native app so any loopback port matches.</summary>
    public bool IsNative => RedirectUris.All(uri => new Uri(uri).IsLoopback);

    /// <summary>
    /// Parses and checks a fetched document against the URL it came from. Returns null with a
    /// reason when the client can't be accepted.
    /// </summary>
    public static CimdDocument? Parse(Uri clientId, byte[] body, out string? error)
    {
        JsonElement root;
        try
        {
            root = JsonDocument.Parse(body).RootElement;
        }
        catch (JsonException)
        {
            error = "the document is not valid JSON";
            return null;
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            error = "the document is not a JSON object";
            return null;
        }

        // The document must describe exactly the URL it was fetched from, or anyone could host a
        // copy of a well-known client's metadata with their own redirect URIs.
        if (!string.Equals(StringProperty(root, "client_id"), clientId.OriginalString, StringComparison.Ordinal))
        {
            error = "the document's client_id does not match its URL";
            return null;
        }

        if (!root.TryGetProperty("redirect_uris", out var redirects) || redirects.ValueKind != JsonValueKind.Array || redirects.GetArrayLength() == 0)
        {
            error = "the document has no redirect_uris";
            return null;
        }

        var redirectUris = new List<string>();
        foreach (var redirect in redirects.EnumerateArray())
        {
            if (redirect.ValueKind != JsonValueKind.String || !OAuthRedirectUris.IsAcceptable(redirect.GetString()))
            {
                error = "every redirect URI must be https, or http on a loopback address, without a fragment";
                return null;
            }
            redirectUris.Add(redirect.GetString()!);
        }

        if (!IsPublicClient(root))
        {
            error = "the client must support token_endpoint_auth_method \"none\"";
            return null;
        }

        // The document lists what the client can use, not what it is granted: every client is
        // registered with the same fixed permissions (OAuthClientPermissions), so extra entries
        // are ignored. claude.ai lists jwt-bearer next to the code flow, for instance.
        if (!Allows(root, "grant_types", GrantTypes.AuthorizationCode)
            || !Allows(root, "response_types", ResponseTypes.Code))
        {
            error = "the document doesn't allow the authorization_code grant with the code response type";
            return null;
        }

        error = null;
        return new CimdDocument(SanitizeName(StringProperty(root, "client_name")) ?? clientId.Host, redirectUris);
    }

    /// <summary>
    /// Printable text only, whitespace collapsed, at most <see cref="MaxClientNameLength"/>
    /// characters. Null when nothing is left. The name is shown on the consent page and in
    /// attribution, so it must not be able to fake layout or hide text.
    /// </summary>
    public static string? SanitizeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;

        var builder = new StringBuilder(name.Length);
        var lastWasSpace = false;
        foreach (var rune in name.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (Rune.IsWhiteSpace(rune) || category is System.Globalization.UnicodeCategory.Control
                    or System.Globalization.UnicodeCategory.Format
                    or System.Globalization.UnicodeCategory.LineSeparator
                    or System.Globalization.UnicodeCategory.ParagraphSeparator)
            {
                if (!lastWasSpace && builder.Length > 0)
                    builder.Append(' ');
                lastWasSpace = true;
                continue;
            }

            if (builder.Length + rune.Utf16SequenceLength > MaxClientNameLength)
                break;
            builder.Append(rune.ToString());
            lastWasSpace = false;
        }

        var result = builder.ToString().Trim();
        return result.Length == 0 ? null : result;
    }

    // Public means "none" is the declared method, or is listed among the supported ones. ChatGPT
    // declares private_key_jwt but lists "none" too; this server only ever treats clients as public.
    private static bool IsPublicClient(JsonElement root)
    {
        var declared = StringProperty(root, "token_endpoint_auth_method");
        if (declared is null or ClientAuthenticationMethods.None)
            return true;

        return root.TryGetProperty("token_endpoint_auth_methods_supported", out var supported)
            && supported.ValueKind == JsonValueKind.Array
            && supported.EnumerateArray().Any(m => m.ValueKind == JsonValueKind.String && m.GetString() == ClientAuthenticationMethods.None);
    }

    // Absent means the RFC 7591 default, which is authorization_code / code.
    private static bool Allows(JsonElement root, string name, string required)
    {
        if (!root.TryGetProperty(name, out var values))
            return true;
        return values.ValueKind == JsonValueKind.Array
            && values.EnumerateArray().Any(v => v.ValueKind == JsonValueKind.String && v.GetString() == required);
    }

    private static string? StringProperty(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
