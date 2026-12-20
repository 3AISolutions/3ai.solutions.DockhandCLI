using System.ComponentModel;
using System.Text.Json.Serialization;
using DockhandCLI.Core.Interfaces;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace DockhandCLI.Mcp.Mcp.Tools;

[McpServerToolType]
public sealed class StackTools
{
    internal const int MaxOutputCharacters = 20_000;

    [McpServerTool(Name = "list_stacks", Title = "List stacks", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Lists the Docker Compose stacks on one environment, with their status and containers.")]
    public static async Task<StackList> ListStacks(
        McpCallContext call,
        [Description(ToolSupport.EnvironmentDescription)] string? environment = null,
        CancellationToken cancellationToken = default)
    {
        var env = await ToolSupport.EnvironmentAsync(call.Api, environment, cancellationToken).ConfigureAwait(false);
        var stacks = await call.Api.GetStacksAsync(env.Id, cancellationToken).ConfigureAwait(false);
        return new StackList(
            ToolSupport.Ref(env),
            stacks.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
                .Select(s => new StackItem(s.Name, s.Status, s.SourceType, s.HasComposeFile, s.Containers ?? []))
                .ToList());
    }

    [McpServerTool(Name = "get_stack_compose", Title = "Get stack compose file", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Returns a stack's compose file (YAML) and where Dockhand keeps it. The stack's .env file is not returned.")]
    public static async Task<StackComposeResult> GetStackCompose(
        McpCallContext call,
        [Description("Stack name (see list_stacks).")] string stack,
        [Description(ToolSupport.EnvironmentDescription)] string? environment = null,
        CancellationToken cancellationToken = default)
    {
        var env = await ToolSupport.EnvironmentAsync(call.Api, environment, cancellationToken).ConfigureAwait(false);
        var compose = await call.Api.GetStackComposeAsync(env.Id, RequireName(stack), cancellationToken).ConfigureAwait(false);
        return new StackComposeResult(ToolSupport.Ref(env), stack.Trim(), compose.Content, compose.ComposePath, compose.StackDir);
    }

    [McpServerTool(Name = "stack_action", Title = "Start, stop, restart, deploy or take down a stack", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = true, UseStructuredContent = true)]
    [Description("""
        Runs a Docker Compose action on a stack: start, stop, restart, deploy (docker compose up, optionally pulling
        newer images first) or down (removes the stack's containers; with removeVolumes also its volumes and their
        data, which can't be undone). Interrupts the stack's services; confirm with the user first. Can take minutes.
        """)]
    public static async Task<StackActionResult> StackAction(
        McpCallContext call,
        [Description("Stack name (see list_stacks).")] string stack,
        [Description("What to do with the stack.")] StackActionKind action,
        [Description(ToolSupport.EnvironmentDescription)] string? environment = null,
        [Description("deploy only: pull newer images before starting.")] bool pull = false,
        [Description("deploy only: build images that have a build section.")] bool build = false,
        [Description("deploy only: recreate containers even if their configuration and image haven't changed.")] bool forceRecreate = false,
        [Description("down only: also delete the stack's named volumes and all their data. Irreversible.")] bool removeVolumes = false,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if ((pull || build || forceRecreate) && action != StackActionKind.Deploy)
        {
            throw new McpException("pull, build and forceRecreate apply to the deploy action only.");
        }

        if (removeVolumes && action != StackActionKind.Down)
        {
            throw new McpException("removeVolumes applies to the down action only.");
        }

        var env = await ToolSupport.EnvironmentAsync(call.Api, environment, cancellationToken).ConfigureAwait(false);
        var name = RequireName(stack);
        var options = new StackActionOptions { Pull = pull, Build = build, ForceRecreate = forceRecreate, RemoveVolumes = removeVolumes };
        var result = await call.Api.RunStackActionAsync(env.Id, name, (StackAction)action, options, ToolSupport.Forward(progress), cancellationToken)
            .ConfigureAwait(false);

        var output = result.Output;
        if (output is { Length: > MaxOutputCharacters })
        {
            output = "…" + output[^MaxOutputCharacters..];
        }

        return new StackActionResult(
            ToolSupport.Ref(env), name, action.ToString().ToLowerInvariant(), result.Success != false && result.Error is null, output, result.Error);
    }

    private static string RequireName(string stack) =>
        string.IsNullOrWhiteSpace(stack) ? throw new McpException("A stack name is required.") : stack.Trim();
}

[JsonConverter(typeof(JsonStringEnumConverter<StackActionKind>))]
public enum StackActionKind
{
    Start = StackAction.Start,
    Stop = StackAction.Stop,
    Restart = StackAction.Restart,
    Deploy = StackAction.Deploy,
    Down = StackAction.Down,
}

public sealed record StackList(EnvironmentRef Environment, IReadOnlyList<StackItem> Stacks);

/// <param name="SourceType">Where the stack comes from, e.g. internal, git or external.</param>
public sealed record StackItem(string Name, string? Status, string? SourceType, bool? HasComposeFile, IReadOnlyList<string> Containers);

public sealed record StackComposeResult(EnvironmentRef Environment, string Stack, string? Content, string? ComposePath, string? StackDirectory);

/// <param name="Output">Docker Compose's output (its end, when long).</param>
public sealed record StackActionResult(EnvironmentRef Environment, string Stack, string Action, bool Success, string? Output, string? Error);
