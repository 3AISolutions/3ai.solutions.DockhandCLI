using DockhandCLI.Mcp.Data;
using DockhandCLI.Mcp.OAuth.Cimd;
using DockhandCLI.Mcp.Options;
using Microsoft.Extensions.Options;
using OpenIddict.Server;
using OpenIddict.Validation;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace DockhandCLI.Mcp.OAuth;

public static class OAuthServerSetup
{
    /// <summary>
    /// The embedded OAuth 2.1 authorization server (OpenIddict) that MCP clients sign in through, its EF Core
    /// stores in <see cref="McpDbContext"/>, and the token validation the /mcp resource server uses.
    /// </summary>
    /// <remarks>
    /// Everything derived from App:PublicBaseUrl is applied through deferred options configuration, so a missing or
    /// malformed base URL fails startup with the usual options validation error.
    /// </remarks>
    public static IServiceCollection AddOAuthServer(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        services.AddOptions<AppSettings>()
            .Bind(configuration.GetSection(AppSettings.SectionName))
            .Validate<IHostEnvironment>(
                (settings, environment) => AppSettings.IsValidPublicBaseUrl(settings.PublicBaseUrl, environment.IsDevelopment()),
                "App:PublicBaseUrl must be the server's public origin, an absolute https URL (http is allowed in Development) with no path, query or fragment. MCP clients use it as the OAuth issuer.")
            .ValidateOnStart();

        services.AddOptions<OAuthSettings>()
            .Bind(configuration.GetSection(OAuthSettings.SectionName))
            .Validate(settings => settings.HasValidLifetimes, "OAuth token lifetimes must be greater than zero.")
            .Validate<IHostEnvironment>(
                (settings, environment) => OAuthSettings.AreCredentialsValid(settings, environment.IsDevelopment()),
                "OAuth:Credentials:Mode must be Certificate, with Signing and Encryption PFX certificates configured, outside Development (see docs/Mcp.md).")
            .ValidateOnStart();

        // Only the credentials mode is read eagerly: it decides which OpenIddict registration to use. Whether that
        // mode is allowed in this environment is checked by the validation above.
        var credentialsMode = configuration.GetSection(OAuthSettings.SectionName).Get<OAuthSettings>()?.Credentials.Mode
            ?? OAuthCredentialsMode.Development;

        services.AddOpenIddict()
            .AddCore(options => options.UseEntityFrameworkCore().UseDbContext<McpDbContext>())
            .AddServer(options =>
            {
                options.SetAuthorizationEndpointUris(OAuthUris.AuthorizationEndpoint)
                    .SetTokenEndpointUris(OAuthUris.TokenEndpoint)
                    .SetRevocationEndpointUris(OAuthUris.RevocationEndpoint);
                // Discovery keeps OpenIddict's defaults: /.well-known/openid-configuration and
                // /.well-known/oauth-authorization-server, which MCP clients try first.

                options.AllowAuthorizationCodeFlow()
                    .AllowRefreshTokenFlow()
                    .RequireProofKeyForCodeExchange();

                options.RegisterScopes(OAuthUris.McpScope, Scopes.OfflineAccess);

                // Registered clients are never given resource permissions: the only resource is /mcp.
                options.IgnoreResourcePermissions();

                switch (credentialsMode)
                {
                    case OAuthCredentialsMode.Development:
                        options.AddDevelopmentSigningCertificate().AddDevelopmentEncryptionCertificate();
                        break;
                    case OAuthCredentialsMode.Ephemeral:
                        options.AddEphemeralSigningKey().AddEphemeralEncryptionKey();
                        break;
                    default:
                        // Certificate: loaded by OAuthServerOptionsSetup.
                        break;
                }

                var aspNetCore = options.UseAspNetCore()
                    .EnableAuthorizationEndpointPassthrough()
                    .EnableTokenEndpointPassthrough()
                    // Authorization errors that can't be redirected to the client reach AuthorizationEndpoints,
                    // which renders an HTML page instead of plain text.
                    .EnableErrorPassthrough();

                // Plain http://localhost while developing. Deployed, TLS ends at the reverse proxy and the forwarded
                // headers make each request https again, so the requirement stays on.
                if (environment.IsDevelopment())
                {
                    aspNetCore.DisableTransportSecurityRequirement();
                }

                options.AddEventHandler(DiscoveryMetadataHandler.Descriptor);
                options.AddEventHandler(CimdAuthorizationHandler.Descriptor);
                options.AddEventHandler(OAuthResponseLogger.AuthorizationDescriptor);
                options.AddEventHandler(OAuthResponseLogger.TokenDescriptor);
                options.AddEventHandler(ConsentRedirectHandler.Descriptor);
            })
            .AddValidation(options =>
            {
                options.UseLocalServer();
                options.UseAspNetCore()
                    // Tokens are accepted in the Authorization header only: query strings end up in logs and
                    // browser history, and form bodies are open to CSRF.
                    .DisableAccessTokenExtractionFromQueryString()
                    .DisableAccessTokenExtractionFromBodyForm();

                // Revoking an authorization or a token takes effect on the next request, not at expiry.
                options.EnableAuthorizationEntryValidation();
                options.EnableTokenEntryValidation();
            });

        services.AddSingleton<IConfigureOptions<OpenIddictServerOptions>, OAuthServerOptionsSetup>();
        services.AddOptions<OpenIddictValidationOptions>()
            .Configure<IOptions<AppSettings>>((options, appSettings) =>
                options.Audiences.Add(OAuthUris.McpResource(appSettings.Value.PublicBaseUrl)));

        services.AddHttpClient(CimdFetcher.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(CimdFetcher.CreateHandler);
        services.AddSingleton<CimdFetcher>();
        services.AddSingleton<CimdClientRegistry>();

        return services;
    }
}

/// <summary>The parts of the server configuration that depend on bound, validated settings.</summary>
internal sealed class OAuthServerOptionsSetup(IOptions<AppSettings> appSettings, IOptions<OAuthSettings> oauthSettings)
    : IConfigureOptions<OpenIddictServerOptions>
{
    public void Configure(OpenIddictServerOptions options)
    {
        var publicBaseUrl = appSettings.Value.PublicBaseUrl;
        var settings = oauthSettings.Value;

        // Never inferred from the Host header, which the client controls.
        options.Issuer = OAuthUris.Issuer(publicBaseUrl);

        foreach (var resource in OAuthUris.McpResourceVariants(publicBaseUrl))
        {
            options.Resources.Add(resource);
        }

        // OAuth 2.1: S256 only (OpenIddict also enables "plain" by default), and the code comes back in the query
        // string only.
        options.CodeChallengeMethods.Clear();
        options.CodeChallengeMethods.Add(CodeChallengeMethods.Sha256);
        options.ResponseModes.Clear();
        options.ResponseModes.Add(ResponseModes.Query);

        options.AccessTokenLifetime = TimeSpan.FromMinutes(settings.AccessTokenLifetimeMinutes);
        options.RefreshTokenLifetime = TimeSpan.FromDays(settings.RefreshTokenLifetimeDays);
        options.AuthorizationCodeLifetime = TimeSpan.FromMinutes(settings.AuthorizationCodeLifetimeMinutes);

        if (settings.Credentials.Mode == OAuthCredentialsMode.Certificate)
        {
            options.SigningCredentials.Add(OAuthCertificates.SigningCredentials(settings.Credentials.Signing));
            options.EncryptionCredentials.Add(OAuthCertificates.EncryptionCredentials(settings.Credentials.Encryption));
        }
    }
}
