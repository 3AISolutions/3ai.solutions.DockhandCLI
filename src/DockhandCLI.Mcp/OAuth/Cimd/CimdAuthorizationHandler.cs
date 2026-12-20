using DockhandCLI.Mcp.Options;
using Microsoft.Extensions.Options;
using OpenIddict.Server;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace DockhandCLI.Mcp.OAuth.Cimd;

/// <summary>
/// Registers (or refreshes) a Client ID Metadata Document client before OpenIddict looks the
/// client up. Runs right after the client_id presence check and before client authentication,
/// which is the first handler to load the application. A rejection here is a validation error,
/// so the user sees the error page and is never redirected.
/// </summary>
public sealed class CimdAuthorizationHandler : IOpenIddictServerHandler<ValidateAuthorizationRequestContext>
{
    public static OpenIddictServerHandlerDescriptor Descriptor { get; }
        = OpenIddictServerHandlerDescriptor.CreateBuilder<ValidateAuthorizationRequestContext>()
            .UseScopedHandler<CimdAuthorizationHandler>()
            .SetOrder(OpenIddictServerHandlers.Authentication.ValidateClientIdParameter.Descriptor.Order + 500)
            .SetType(OpenIddictServerHandlerType.Custom)
            .Build();

    private readonly CimdClientRegistry _registry;
    private readonly IOptionsMonitor<OAuthSettings> _settings;

    public CimdAuthorizationHandler(CimdClientRegistry registry, IOptionsMonitor<OAuthSettings> settings)
    {
        _registry = registry;
        _settings = settings;
    }

    public async ValueTask HandleAsync(ValidateAuthorizationRequestContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!_settings.CurrentValue.Cimd.Enabled || !CimdClientRegistry.IsMetadataUrl(context.ClientId))
            return;

        var error = await _registry.EnsureRegisteredAsync(context.ClientId!, context.CancellationToken);
        if (error is not null)
            context.Reject(Errors.InvalidClient, $"The client metadata document can't be used: {error}.");
    }
}
