using System.Net;
using System.Reflection;
using DockhandCLI.Core.Interfaces;
using DockhandCLI.Infrastructure.Api;
using DockhandCLI.Infrastructure.Authentication;
using DockhandCLI.Infrastructure.Configuration;
using DockhandCLI.Infrastructure.SelfManagement;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace DockhandCLI.Infrastructure;

public static class ServiceCollectionExtensions
{
    /// <summary>Registers configuration storage, credential storage and the Dockhand API client factory.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="paths">Configuration directory; defaults to the OS-specific location.</param>
    /// <param name="primaryHandler">Replaces the HTTP handler (used by tests to fake the API).</param>
    public static IServiceCollection AddDockhandInfrastructure(
        this IServiceCollection services,
        ConfigPaths? paths = null,
        Func<HttpMessageHandler>? primaryHandler = null)
    {
        services.AddSingleton(paths ?? ConfigPaths.FromEnvironment());
        services.AddSingleton<IConfigStore, JsonConfigStore>();
        services.AddSingleton<IProcessRunner, ProcessRunner>();
        services.AddSingleton<ICredentialManager, CredentialManager>();
        services.AddDockhandApiClient("DockhandCLI", primaryHandler);

        // Self-update talks to GitHub only; release downloads redirect to GitHub's download host.
        services.AddHttpClient(SelfUpdater.HttpClientName, client =>
            {
                client.DefaultRequestHeaders.UserAgent.ParseAdd($"DockhandCLI/{Version}");
                client.Timeout = TimeSpan.FromMinutes(10);
            })
            .RemoveAllLoggers();
        services.AddSingleton(sp => new SelfUpdater(sp.GetRequiredService<IHttpClientFactory>(), sp.GetRequiredService<IProcessRunner>()));
        services.AddSingleton<PathInstaller>();

        return services;
    }

    /// <summary>
    /// Registers only the Dockhand API client factory and its HTTP client: no configuration file, OS credential
    /// store or self-update. Clients are created with an explicit token (<see cref="IDockhandApiFactory.Create"/>),
    /// unless an <see cref="ICredentialManager"/> is registered as well.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="product">Product name sent in the User-Agent header, e.g. <c>DockhandMcp</c>.</param>
    /// <param name="primaryHandler">Replaces the HTTP handler (used by tests to fake the API).</param>
    public static IServiceCollection AddDockhandApiClient(
        this IServiceCollection services,
        string product,
        Func<HttpMessageHandler>? primaryHandler = null)
    {
        services.TryAddSingleton<ApiClientOptions>();
        services.TryAddSingleton<IDockhandApiFactory>(sp => new DockhandApiFactory(
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetService<ICredentialManager>(),
            sp.GetRequiredService<ApiClientOptions>(),
            sp.GetRequiredService<ILoggerFactory>()));

        services.AddHttpClient(DockhandApiFactory.HttpClientName, client =>
            {
                client.DefaultRequestHeaders.UserAgent.ParseAdd($"{product}/{Version}");
            })
            .ConfigurePrimaryHttpMessageHandler(primaryHandler ?? (() => new SocketsHttpHandler
            {
                // Cookies are handled per client (login sessions), never shared between endpoints.
                UseCookies = false,
                // Redirects could carry the Authorization header to another host; report them instead.
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.All,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            }))
            // The built-in HTTP logging is replaced by the client's own, which never logs headers.
            .RemoveAllLoggers();

        return services;
    }

    private static string Version { get; } = typeof(ServiceCollectionExtensions).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "1.0.0";
}
