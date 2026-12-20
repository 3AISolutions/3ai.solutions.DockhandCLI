using OpenIddict.Abstractions;
using System.Collections.Immutable;
using System.Text.Json;

namespace DockhandCLI.Mcp.OAuth;

/// <summary>How far the app can vouch for who an OAuth client is.</summary>
public enum OAuthClientTrust
{
    /// <summary>Registered by an administrator (or seeded).</summary>
    PreRegistered,

    /// <summary>A Client ID Metadata Document fetched from an allow-listed host.</summary>
    VerifiedHost
}

/// <summary>Properties stored on the OpenIddict applications the app registers itself.</summary>
public static class OAuthClientProperties
{
    /// <summary>How the client got here: <see cref="SourceCimd"/>; absent for pre-registered clients.</summary>
    public const string Source = "source";
    public const string SourceCimd = "cimd";

    /// <summary>For CIMD clients, the host their metadata document was fetched from.</summary>
    public const string VerifiedHost = "verified_host";

    public static async Task<(OAuthClientTrust Trust, string? VerifiedHost)> GetTrustAsync(IOpenIddictApplicationManager manager, object application, CancellationToken cancellationToken = default) =>
        GetTrust(await manager.GetPropertiesAsync(application, cancellationToken));

    public static (OAuthClientTrust Trust, string? VerifiedHost) GetTrust(ImmutableDictionary<string, JsonElement> properties) =>
        String(properties, Source) == SourceCimd
            ? (OAuthClientTrust.VerifiedHost, String(properties, VerifiedHost))
            : (OAuthClientTrust.PreRegistered, null);

    /// <summary>The same, from the raw JSON the EF store keeps in the Properties column.</summary>
    public static (OAuthClientTrust Trust, string? VerifiedHost) GetTrust(string? propertiesJson) =>
        GetTrust(string.IsNullOrEmpty(propertiesJson)
            ? ImmutableDictionary<string, JsonElement>.Empty
            : JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(propertiesJson)!.ToImmutableDictionary());

    public static string? String(ImmutableDictionary<string, JsonElement> properties, string name) =>
        properties.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
