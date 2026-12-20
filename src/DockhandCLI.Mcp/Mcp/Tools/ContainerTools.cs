using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using DockhandCLI.Core.Interfaces;
using DockhandCLI.Core.Services;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace DockhandCLI.Mcp.Mcp.Tools;

[McpServerToolType]
public sealed class ContainerTools
{
    /// <summary>Logs returned to the agent are cut to their last characters beyond this.</summary>
    internal const int MaxLogCharacters = 100_000;

    internal const int MaxLogLines = 5_000;

    [McpServerTool(Name = "list_containers", Title = "List containers", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Lists the containers on one environment (or on every environment when searching), with image, state and status. Use search to find containers by name or image.")]
    public static async Task<ContainerList> ListContainers(
        McpCallContext call,
        [Description(ToolSupport.EnvironmentDescription + " With search and no environment, every environment is searched.")] string? environment = null,
        [Description("Only containers whose name or image contains this text (case-insensitive).")] string? search = null,
        [Description("Include stopped containers. Default true.")] bool includeStopped = true,
        CancellationToken cancellationToken = default)
    {
        var term = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        var environments = term is not null && string.IsNullOrWhiteSpace(environment)
            ? await call.Api.GetEnvironmentsAsync(cancellationToken).ConfigureAwait(false)
            : [await ToolSupport.EnvironmentAsync(call.Api, environment, cancellationToken).ConfigureAwait(false)];

        var items = new List<ContainerItem>();
        var errors = new List<string>();
        foreach (var env in environments)
        {
            try
            {
                var containers = await call.Api.GetContainersAsync(env.Id, includeStopped, cancellationToken).ConfigureAwait(false);
                items.AddRange(containers
                    .Where(c => term is null || ContainerSearch.IsMatch(c, term))
                    .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(c => new ContainerItem(ToolSupport.Ref(env), ToolSupport.ShortId(c.Id), c.Name.TrimStart('/'), c.Image, c.State, c.Status)));
            }
            catch (Core.Models.DockhandException ex) when (environments.Count > 1)
            {
                errors.Add($"{env.Name} ({env.Id}): {McpToolFilters.ForAgent(ex.Message)}");
            }
        }

        return new ContainerList(items, errors);
    }

    [McpServerTool(Name = "inspect_container", Title = "Inspect container", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Returns Docker's full inspect data for one container: configuration, environment variables, mounts, networks, ports, restart policy and state.")]
    public static async Task<JsonElement> InspectContainer(
        McpCallContext call,
        [Description(ToolSupport.ContainerDescription)] string container,
        [Description(ToolSupport.EnvironmentDescription)] string? environment = null,
        CancellationToken cancellationToken = default)
    {
        var env = await ToolSupport.EnvironmentAsync(call.Api, environment, cancellationToken).ConfigureAwait(false);
        var target = await ToolSupport.ContainerAsync(call.Api, env, container, cancellationToken).ConfigureAwait(false);
        return await call.Api.InspectContainerAsync(env.Id, target.Id, cancellationToken).ConfigureAwait(false);
    }

    [McpServerTool(Name = "get_container_logs", Title = "Get container logs", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Returns the last lines of a container's logs (stdout and stderr). Narrow with since/until for a time window.")]
    public static async Task<ContainerLogResult> GetContainerLogs(
        McpCallContext call,
        [Description(ToolSupport.ContainerDescription)] string container,
        [Description(ToolSupport.EnvironmentDescription)] string? environment = null,
        [Description("Number of lines from the end, 1 to 5000. Default 200.")] int tail = 200,
        [Description("Only logs after this time: an RFC 3339 timestamp, a Unix timestamp, or a relative duration such as 30m or 2h.")] string? since = null,
        [Description("Only logs before this time, in the same formats as since.")] string? until = null,
        CancellationToken cancellationToken = default)
    {
        if (tail is < 1 or > MaxLogLines)
        {
            throw new McpException($"tail must be between 1 and {MaxLogLines}.");
        }

        var env = await ToolSupport.EnvironmentAsync(call.Api, environment, cancellationToken).ConfigureAwait(false);
        var target = await ToolSupport.ContainerAsync(call.Api, env, container, cancellationToken).ConfigureAwait(false);
        var logs = await call.Api.GetContainerLogsAsync(env.Id, target.Id, tail, Blank(since), Blank(until), cancellationToken).ConfigureAwait(false);

        var text = logs.Logs;
        var truncated = text.Length > MaxLogCharacters;
        if (truncated)
        {
            text = text[^MaxLogCharacters..];
        }

        return new ContainerLogResult(ToolSupport.Ref(env), target.Name.TrimStart('/'), text, truncated);
    }

    [McpServerTool(Name = "container_action", Title = "Start, stop or restart a container", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Starts, stops, restarts, pauses or unpauses one container. Stopping or restarting interrupts whatever the container serves; confirm with the user first.")]
    public static async Task<ContainerActionResult> ContainerAction(
        McpCallContext call,
        [Description(ToolSupport.ContainerDescription)] string container,
        [Description("What to do with the container.")] ContainerActionKind action,
        [Description(ToolSupport.EnvironmentDescription)] string? environment = null,
        CancellationToken cancellationToken = default)
    {
        var env = await ToolSupport.EnvironmentAsync(call.Api, environment, cancellationToken).ConfigureAwait(false);
        var target = await ToolSupport.ContainerAsync(call.Api, env, container, cancellationToken).ConfigureAwait(false);
        var result = await call.Api.RunContainerActionAsync(env.Id, target.Id, (ContainerAction)action, cancellationToken).ConfigureAwait(false);

        var success = result.Success != false && result.Error is null;
        return new ContainerActionResult(ToolSupport.Ref(env), target.Name.TrimStart('/'), action.ToString().ToLowerInvariant(), success, result.Error);
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

[JsonConverter(typeof(JsonStringEnumConverter<ContainerActionKind>))]
public enum ContainerActionKind
{
    Start = ContainerAction.Start,
    Stop = ContainerAction.Stop,
    Restart = ContainerAction.Restart,
    Pause = ContainerAction.Pause,
    Unpause = ContainerAction.Unpause,
}

/// <param name="Errors">Environments that couldn't be listed, when several were searched.</param>
public sealed record ContainerList(IReadOnlyList<ContainerItem> Containers, IReadOnlyList<string> Errors);

/// <param name="Id">Docker's short container id.</param>
/// <param name="State">running, exited, paused, restarting, created or dead.</param>
/// <param name="Status">Docker's status text, e.g. "Up 2 hours (healthy)".</param>
public sealed record ContainerItem(EnvironmentRef Environment, string Id, string Name, string Image, string State, string Status);

/// <param name="Truncated">The logs were longer than 100,000 characters and only their end is returned.</param>
public sealed record ContainerLogResult(EnvironmentRef Environment, string Container, string Logs, bool Truncated);

public sealed record ContainerActionResult(EnvironmentRef Environment, string Container, string Action, bool Success, string? Error);
