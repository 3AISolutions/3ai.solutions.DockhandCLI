using System.ComponentModel;
using System.Text.Json;
using DockhandCLI.Mcp.Data;
using DockhandCLI.Mcp.Dockhand;
using ModelContextProtocol.Server;

namespace DockhandCLI.Mcp.Mcp.Tools;

[McpServerToolType]
public sealed class DockhandTools
{
    [McpServerTool(Name = "whoami", Title = "Who am I", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Returns the Dockhand server and account this connection acts for, and the app (you) it connected as. Everything you do happens with exactly this account's access in Dockhand.")]
    public static WhoAmIResult WhoAmI(McpCallContext call, DockhandConnection dockhand)
    {
        var credential = call.Caller.Credential;
        return new WhoAmIResult(
            dockhand.DisplayName,
            dockhand.Endpoint.BaseUrl,
            credential.DisplayName,
            credential.Username,
            credential.Email,
            credential.IsAdmin,
            credential.Kind == CredentialKind.Password ? "password" : "api-token",
            credential.TokenHint,
            credential.TokenExpiresAt,
            credential.CreatedAt,
            call.Caller.AgentName,
            call.Caller.ClientId);
    }

    [McpServerTool(Name = "list_environments", Title = "List environments", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Lists the Docker environments (hosts) in Dockhand that this account can access. Other tools take an environment by name or id.")]
    public static async Task<EnvironmentList> ListEnvironments(McpCallContext call, CancellationToken cancellationToken)
    {
        var environments = await call.Api.GetEnvironmentsAsync(cancellationToken).ConfigureAwait(false);
        return new EnvironmentList(
            environments.Select(e => new EnvironmentItem(e.Id, e.Name, e.ConnectionType, e.Host, e.Port, e.PublicIp, e.Timezone)).ToList(),
            call.Api.Endpoint.DefaultEnvironment);
    }

    [McpServerTool(Name = "list_images", Title = "List images", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Lists the Docker images on one environment, with their tags, size and creation time.")]
    public static async Task<ImageList> ListImages(
        McpCallContext call,
        [Description(ToolSupport.EnvironmentDescription)] string? environment = null,
        CancellationToken cancellationToken = default)
    {
        var env = await ToolSupport.EnvironmentAsync(call.Api, environment, cancellationToken).ConfigureAwait(false);
        var images = await call.Api.GetImagesAsync(env.Id, cancellationToken).ConfigureAwait(false);
        return new ImageList(
            ToolSupport.Ref(env),
            images.Select(i => new ImageItem(
                    ToolSupport.ShortId(i.Id.Replace("sha256:", "", StringComparison.Ordinal)),
                    i.RepoTags?.Where(t => t != "<none>:<none>").ToList() ?? [],
                    i.Size,
                    i.Created is { } created ? DateTimeOffset.FromUnixTimeSeconds(created) : null))
                .OrderBy(i => i.Tags.FirstOrDefault() ?? "~", StringComparer.OrdinalIgnoreCase)
                .ToList());
    }

    [McpServerTool(Name = "get_system_info", Title = "Get system info", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Returns Dockhand's system information: its version, and for an environment, the Docker host's details (engine version, OS, CPUs, memory, container and image counts).")]
    public static async Task<JsonElement> GetSystemInfo(
        McpCallContext call,
        [Description("Docker environment, by name or numeric id. Omit for Dockhand's own information only.")] string? environment = null,
        CancellationToken cancellationToken = default)
    {
        int? id = null;
        if (!string.IsNullOrWhiteSpace(environment))
        {
            id = (await ToolSupport.EnvironmentAsync(call.Api, environment, cancellationToken).ConfigureAwait(false)).Id;
        }

        return await call.Api.GetSystemInfoAsync(id, cancellationToken).ConfigureAwait(false);
    }
}

/// <param name="Dockhand">The Dockhand server's display name.</param>
/// <param name="DockhandUrl">The Dockhand server's URL.</param>
/// <param name="User">Who this connection acts as. For a pasted API token Dockhand doesn't reveal the user, so only the token is shown.</param>
/// <param name="SignInMethod">"password" (this server created a token for the connection) or "api-token" (the user pasted their own).</param>
/// <param name="Token">The Dockhand API token's prefix and last characters.</param>
/// <param name="TokenExpiresAt">When the connection's Dockhand token expires, if it does; the user must reconnect then.</param>
/// <param name="AgentName">The name of the app this connection was made with, e.g. "Claude".</param>
public sealed record WhoAmIResult(
    string Dockhand,
    string DockhandUrl,
    string User,
    string? Username,
    string? Email,
    bool? IsAdmin,
    string SignInMethod,
    string Token,
    DateTime? TokenExpiresAt,
    DateTime ConnectedAt,
    string AgentName,
    string ClientId);

public sealed record EnvironmentList(IReadOnlyList<EnvironmentItem> Environments, int? DefaultEnvironment);

public sealed record EnvironmentItem(int Id, string Name, string? ConnectionType, string? Host, int? Port, string? PublicIp, string? Timezone);

public sealed record ImageList(EnvironmentRef Environment, IReadOnlyList<ImageItem> Images);

/// <param name="Size">Size in bytes.</param>
public sealed record ImageItem(string Id, IReadOnlyList<string> Tags, long? Size, DateTimeOffset? Created);
