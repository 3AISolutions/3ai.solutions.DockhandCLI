using DockhandCLI.Mcp.Options;
using Microsoft.Extensions.Options;
using System.Net;
using System.Net.Sockets;

namespace DockhandCLI.Mcp.OAuth.Cimd;

/// <summary>The outcome of fetching a metadata document.</summary>
public sealed record CimdFetchResult(byte[]? Body, TimeSpan CacheFor, string? Failure)
{
    public bool Succeeded => Body is not null;

    public static CimdFetchResult Failed(string reason) => new(null, TimeSpan.Zero, reason);
}

/// <summary>
/// Fetches Client ID Metadata Documents: HTTPS only, redirects not followed, a short timeout, a
/// capped body and (at connection time) no private, loopback, link-local or metadata addresses.
/// </summary>
public sealed class CimdFetcher
{
    public const string HttpClientName = "cimd";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IOptionsMonitor<OAuthSettings> _settings;
    private readonly ILogger<CimdFetcher> _logger;

    public CimdFetcher(IHttpClientFactory httpClientFactory, IOptionsMonitor<OAuthSettings> settings, ILogger<CimdFetcher> logger)
    {
        _httpClientFactory = httpClientFactory;
        _settings = settings;
        _logger = logger;
    }

    public async Task<CimdFetchResult> FetchAsync(Uri url, CancellationToken cancellationToken)
    {
        var settings = _settings.CurrentValue.Cimd;
        if (url.Scheme != Uri.UriSchemeHttps)
            return CimdFetchResult.Failed("the client_id is not an https URL");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Accept.ParseAdd("application/json");

            using var response = await _httpClientFactory.CreateClient(HttpClientName)
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);

            if (response.StatusCode != HttpStatusCode.OK)
                return CimdFetchResult.Failed($"the document request returned {(int)response.StatusCode}");

            if (response.Content.Headers.ContentLength > settings.MaxDocumentBytes)
                return CimdFetchResult.Failed("the document is too large");

            var body = await ReadCappedAsync(response.Content, settings.MaxDocumentBytes, timeout.Token);
            if (body is null)
                return CimdFetchResult.Failed("the document is too large");

            return new CimdFetchResult(body, CacheLifetime(response, settings), null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return CimdFetchResult.Failed("the document request timed out");
        }
        catch (HttpRequestException ex)
        {
            _logger.LogInformation(ex, "Fetching the client metadata document {Url} failed", url);
            return CimdFetchResult.Failed("the document could not be fetched");
        }
    }

    /// <summary>
    /// The primary handler for the "cimd" client. Redirects are never followed (a redirect could
    /// lead to a host that isn't allow-listed), no proxy is used, and every resolved address is
    /// checked before connecting, so a public name pointing at an internal address is refused too.
    /// </summary>
    public static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.All,
        ConnectTimeout = TimeSpan.FromSeconds(5),
        ConnectCallback = async (context, cancellationToken) =>
        {
            var addresses = IPAddress.TryParse(context.DnsEndPoint.Host, out var literal)
                ? [literal]
                : await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellationToken);

            if (addresses.Length == 0 || addresses.Any(ForbiddenAddresses.Contains))
                throw new HttpRequestException($"Refusing to connect to {context.DnsEndPoint.Host}: it resolves to a non-public address.");

            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    };

    private static TimeSpan CacheLifetime(HttpResponseMessage response, CimdSettings settings)
    {
        var min = TimeSpan.FromMinutes(settings.MinCacheMinutes);
        var max = TimeSpan.FromHours(settings.MaxCacheHours);
        var cacheControl = response.Headers.CacheControl;
        if (cacheControl is null || cacheControl.NoStore || cacheControl.NoCache || cacheControl.MaxAge is not { } maxAge)
            return min;
        return maxAge < min ? min : maxAge > max ? max : maxAge;
    }

    // Null when the body is larger than the cap (a missing or lying Content-Length included).
    private static async Task<byte[]?> ReadCappedAsync(HttpContent content, int maxBytes, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        var buffer = new byte[maxBytes + 1];
        var total = 0;
        int read;
        while (total < buffer.Length && (read = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken)) > 0)
            total += read;
        return total > maxBytes ? null : buffer[..total];
    }
}

/// <summary>Addresses a metadata fetch must never reach.</summary>
public static class ForbiddenAddresses
{
    private static readonly IPNetwork[] Networks =
    [
        IPNetwork.Parse("0.0.0.0/8"),        // "this" network
        IPNetwork.Parse("10.0.0.0/8"),       // private
        IPNetwork.Parse("100.64.0.0/10"),    // carrier-grade NAT (also Alibaba's metadata address)
        IPNetwork.Parse("127.0.0.0/8"),      // loopback
        IPNetwork.Parse("169.254.0.0/16"),   // link-local, including the cloud metadata address 169.254.169.254
        IPNetwork.Parse("172.16.0.0/12"),    // private
        IPNetwork.Parse("192.0.0.0/24"),     // IETF protocol assignments
        IPNetwork.Parse("192.168.0.0/16"),   // private
        IPNetwork.Parse("198.18.0.0/15"),    // benchmarking
        IPNetwork.Parse("224.0.0.0/4"),      // multicast
        IPNetwork.Parse("240.0.0.0/4"),      // reserved, including broadcast
        IPNetwork.Parse("::/128"),           // unspecified
        IPNetwork.Parse("::1/128"),          // loopback
        IPNetwork.Parse("fc00::/7"),         // unique local (including fd00:ec2::254, the AWS IPv6 metadata address)
        IPNetwork.Parse("fe80::/10"),        // link-local
        IPNetwork.Parse("ff00::/8"),         // multicast
    ];

    public static bool Contains(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        return Networks.Any(network => network.Contains(address));
    }
}
