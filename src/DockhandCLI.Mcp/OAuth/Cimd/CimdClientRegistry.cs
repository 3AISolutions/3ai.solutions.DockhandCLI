using DockhandCLI.Mcp.Options;
using DockhandCLI.Mcp.OAuth;
using Microsoft.Extensions.Options;
using OpenIddict.Abstractions;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace DockhandCLI.Mcp.OAuth.Cimd;

/// <summary>
/// Turns an https client_id into an OpenIddict application, from the metadata document at that URL.
/// The document is cached on the application (its expiry in <see cref="ExpiresAtProperty"/>) and
/// re-fetched on the first authorization request after it goes stale.
/// </summary>
/// <remarks>
/// Works in DI scopes of its own. OpenIddict's application cache is scoped and remembers misses,
/// and a failed insert stays tracked by the scoped DbContext; doing this inside the request's
/// scope would leave either behind for the lookups OpenIddict makes right after.
/// </remarks>
public sealed class CimdClientRegistry
{
    public const string FetchedAtProperty = "fetched_at";
    public const string ExpiresAtProperty = "expires_at";
    public const string DocumentHashProperty = "document_sha256";

    /// <summary>The longest client_id accepted. Keeps stored client ids and log lines bounded.</summary>
    public const int MaxClientIdLength = 400;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly CimdFetcher _fetcher;
    private readonly IOptionsMonitor<OAuthSettings> _settings;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<CimdClientRegistry> _logger;

    public CimdClientRegistry(
        IServiceScopeFactory scopeFactory,
        CimdFetcher fetcher,
        IOptionsMonitor<OAuthSettings> settings,
        TimeProvider timeProvider,
        ILogger<CimdClientRegistry> logger)
    {
        _scopeFactory = scopeFactory;
        _fetcher = fetcher;
        _settings = settings;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    /// <summary>True for a client_id that is meant as a metadata document URL.</summary>
    public static bool IsMetadataUrl(string? clientId) =>
        clientId is not null
        && (clientId.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || clientId.StartsWith("http://", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Makes sure an application exists for <paramref name="clientId"/> and reflects a current
    /// document. Returns an error description when the client must be rejected.
    /// </summary>
    public async Task<string?> EnsureRegisteredAsync(string clientId, CancellationToken cancellationToken)
    {
        var settings = _settings.CurrentValue.Cimd;

        if (!TryParseClientId(clientId, out var url, out var error))
            return error;

        // Checked before anything touches the network.
        if (!settings.AllowAnyHost && !settings.EffectiveAllowedHosts.Contains(url.Host, StringComparer.OrdinalIgnoreCase))
            return $"client metadata documents are not accepted from {url.Host}";

        using var scope = _scopeFactory.CreateScope();
        var applications = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();
        var application = await applications.FindByClientIdAsync(clientId, cancellationToken);
        var now = _timeProvider.GetUtcNow();

        if (application is not null)
        {
            var properties = await applications.GetPropertiesAsync(application, cancellationToken);

            // Registered some other way (an administrator gave a client a URL-shaped ID): not ours to refresh.
            if (OAuthClientProperties.String(properties, OAuthClientProperties.Source) != OAuthClientProperties.SourceCimd)
                return null;

            if (DateProperty(properties, ExpiresAtProperty) > now)
                return null;
        }

        var fetched = await _fetcher.FetchAsync(url, cancellationToken);
        if (!fetched.Succeeded)
        {
            // A stored copy that is merely stale keeps working through a short outage at the client's host.
            if (application is not null
                && DateProperty(await applications.GetPropertiesAsync(application, cancellationToken), FetchedAtProperty) is { } fetchedAt
                && fetchedAt > now.AddDays(-settings.StaleFallbackDays))
            {
                _logger.LogWarning("Re-fetching the client metadata document {ClientId} failed ({Reason}); using the copy fetched at {FetchedAt}",
                    clientId, fetched.Failure, fetchedAt);
                return null;
            }

            return fetched.Failure;
        }

        var document = CimdDocument.Parse(url, fetched.Body!, out error);
        if (document is null)
        {
            _logger.LogInformation("Rejected the client metadata document {ClientId}: {Reason}", clientId, error);
            return error;
        }

        var descriptor = CreateDescriptor(url, document, fetched, now);
        try
        {
            if (application is null)
                await applications.CreateAsync(descriptor, cancellationToken);
            else
                await applications.UpdateAsync(application, descriptor, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Two authorization requests for the same client can race to create or refresh it.
            // The unique index on ClientId (or the row's concurrency token) lets one win, and the
            // other uses its row, looked up in a fresh scope.
            using var retryScope = _scopeFactory.CreateScope();
            if (await retryScope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>()
                    .FindByClientIdAsync(clientId, cancellationToken) is null)
                throw;
            _logger.LogDebug(ex, "Client {ClientId} was registered or refreshed concurrently", clientId);
        }

        return null;
    }

    private static OpenIddictApplicationDescriptor CreateDescriptor(Uri url, CimdDocument document, CimdFetchResult fetched, DateTimeOffset now)
    {
        var descriptor = new OpenIddictApplicationDescriptor
        {
            ClientId = url.OriginalString,
            ClientType = ClientTypes.Public,
            // Native lets a loopback redirect registered without a port match any port.
            ApplicationType = document.IsNative ? ApplicationTypes.Native : ApplicationTypes.Web,
            DisplayName = document.ClientName
        };

        foreach (var redirect in document.RedirectUris)
            descriptor.RedirectUris.Add(new Uri(redirect));

        OAuthClientPermissions.AddPublicClientPermissions(descriptor);

        descriptor.Properties[OAuthClientProperties.Source] = JsonSerializer.SerializeToElement(OAuthClientProperties.SourceCimd);
        descriptor.Properties[OAuthClientProperties.VerifiedHost] = JsonSerializer.SerializeToElement(url.Host);
        descriptor.Properties[FetchedAtProperty] = JsonSerializer.SerializeToElement(now.ToString("O", CultureInfo.InvariantCulture));
        descriptor.Properties[ExpiresAtProperty] = JsonSerializer.SerializeToElement(now.Add(fetched.CacheFor).ToString("O", CultureInfo.InvariantCulture));
        descriptor.Properties[DocumentHashProperty] = JsonSerializer.SerializeToElement(Convert.ToHexStringLower(SHA256.HashData(fetched.Body!)));

        return descriptor;
    }

    /// <summary>
    /// An https URL with a path and no user info, fragment or dot segments, written in its
    /// normalised form so that exactly one string names each client.
    /// </summary>
    private static bool TryParseClientId(string clientId, out Uri url, out string? error)
    {
        url = null!;
        error = null;

        if (clientId.Length > MaxClientIdLength)
            error = "the client_id is too long";
        else if (!Uri.TryCreate(clientId, UriKind.Absolute, out var parsed) || parsed.Scheme != Uri.UriSchemeHttps)
            error = "a URL client_id must use https";
        else if (parsed.AbsolutePath == "/" || !string.IsNullOrEmpty(parsed.UserInfo) || !string.IsNullOrEmpty(parsed.Fragment) || clientId.Contains('#'))
            error = "a URL client_id must have a path and no user info or fragment";
        else if (!string.Equals(parsed.AbsoluteUri, clientId, StringComparison.Ordinal) || clientId.Contains("/./") || clientId.Contains("/../"))
            error = "a URL client_id must be in normalised form";
        else
            url = parsed;

        return error is null;
    }

    private static DateTimeOffset? DateProperty(System.Collections.Immutable.ImmutableDictionary<string, JsonElement> properties, string name) =>
        OAuthClientProperties.String(properties, name) is { } value
        && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var date)
            ? date
            : null;
}
