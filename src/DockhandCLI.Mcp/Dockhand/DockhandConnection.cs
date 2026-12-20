using DockhandCLI.Core.Interfaces;
using DockhandCLI.Core.Models;
using DockhandCLI.Mcp.Options;
using Microsoft.Extensions.Options;

namespace DockhandCLI.Mcp.Dockhand;

/// <summary>The configured Dockhand installation, and API clients bound to it.</summary>
public sealed class DockhandConnection(IDockhandApiFactory factory, IOptions<DockhandSettings> settings)
{
    private readonly Lazy<EndpointConfig> _endpoint = new(() =>
    {
        var value = settings.Value;
        var url = new Uri(value.BaseUrl);
        return new EndpointConfig
        {
            // Dockhand error messages name the endpoint by its alias: the host reads naturally there.
            Alias = url.Host,
            BaseUrl = value.BaseUrl.TrimEnd('/'),
            DefaultEnvironment = value.DefaultEnvironment,
            TimeoutSeconds = value.RequestTimeoutSeconds,
        };
    });

    public EndpointConfig Endpoint => _endpoint.Value;

    public string DisplayName => settings.Value.EffectiveDisplayName;

    /// <summary>A client authenticated with <paramref name="token"/>, or anonymous (for login and public routes).</summary>
    public IDockhandApi Create(string? token) => factory.Create(Endpoint, token);
}

/// <summary>
/// Whether the Dockhand server has authentication turned on. With it off, Dockhand accepts any request, so this
/// server would not be acting "as the signed-in user" at all: sign-in and tools refuse to run then.
/// </summary>
public sealed class DockhandAuthStatus(DockhandConnection connection, TimeProvider time, ILogger<DockhandAuthStatus> logger)
{
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(5);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private (bool Enabled, DateTimeOffset CheckedAt)? _last;

    public const string DisabledMessage =
        "This Dockhand server has authentication turned off, so it can't tell users apart and this MCP server won't act on it. Turn on authentication in Dockhand (Settings → Authentication) first.";

    /// <summary>True or false from Dockhand, cached for a few minutes; null when Dockhand couldn't be asked.</summary>
    public async Task<bool?> IsEnabledAsync(CancellationToken cancellationToken)
    {
        if (_last is { } last && time.GetUtcNow() - last.CheckedAt < CacheDuration)
        {
            return last.Enabled;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_last is { } again && time.GetUtcNow() - again.CheckedAt < CacheDuration)
            {
                return again.Enabled;
            }

            var session = await connection.Create(null).GetSessionAsync(cancellationToken).ConfigureAwait(false);
            _last = (session.AuthEnabled, time.GetUtcNow());
            if (!session.AuthEnabled)
            {
                logger.LogError("Dockhand at {BaseUrl} has authentication turned off; sign-in and tools are refused", connection.Endpoint.BaseUrl);
            }

            return session.AuthEnabled;
        }
        catch (DockhandException ex)
        {
            logger.LogWarning("Could not ask Dockhand whether authentication is on: {Message}", ex.Message);
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }
}
