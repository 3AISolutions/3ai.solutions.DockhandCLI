using System.Text.Json;
using DockhandCLI.Core.Interfaces;
using DockhandCLI.Core.Models;
using DockhandCLI.Core.Services;
using ModelContextProtocol;

namespace DockhandCLI.Mcp.Mcp.Tools;

/// <summary>Shared lookups for tools: environments and containers by name or id, and job progress.</summary>
internal static class ToolSupport
{
    public const string EnvironmentDescription =
        "Docker environment, by name or numeric id (see list_environments). Optional when Dockhand has only one environment or a default is configured.";

    public const string ContainerDescription = "Container name, full id, or an unambiguous id prefix of at least 12 characters.";

    /// <summary>
    /// The environment a tool works on: the one named, else the server's configured default, else the only one. Never
    /// guesses between several: the agent is told which exist and asked to choose.
    /// </summary>
    public static async Task<DockerEnvironment> EnvironmentAsync(IDockhandApi api, string? environment, CancellationToken cancellationToken)
    {
        var environments = await api.GetEnvironmentsAsync(cancellationToken).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(environment))
        {
            return EnvironmentResolver.Match(environments, environment.Trim(), api.Endpoint.Alias);
        }

        if (api.Endpoint.DefaultEnvironment is { } id && environments.FirstOrDefault(e => e.Id == id) is { } configured)
        {
            return configured;
        }

        return environments.Count switch
        {
            0 => throw new McpException("You have no Docker environments you can access in Dockhand."),
            1 => environments[0],
            _ => throw new McpException(
                $"Dockhand has {environments.Count} environments, so say which one: {string.Join(", ", environments.Select(e => $"{e.Name} (id {e.Id})"))}. Pass it as the environment argument."),
        };
    }

    /// <summary>All environments when none is named; otherwise just that one.</summary>
    public static async Task<IReadOnlyList<DockerEnvironment>> EnvironmentsAsync(IDockhandApi api, string? environment, CancellationToken cancellationToken) =>
        string.IsNullOrWhiteSpace(environment)
            ? await api.GetEnvironmentsAsync(cancellationToken).ConfigureAwait(false)
            : [await EnvironmentAsync(api, environment, cancellationToken).ConfigureAwait(false)];

    public static async Task<ContainerSummary> ContainerAsync(IDockhandApi api, DockerEnvironment environment, string container, CancellationToken cancellationToken)
    {
        var containers = await api.GetContainersAsync(environment.Id, includeStopped: true, cancellationToken).ConfigureAwait(false);
        return ContainerResolver.Resolve(containers, container, $"environment '{environment.Name}' ({environment.Id})");
    }

    public static EnvironmentRef Ref(DockerEnvironment environment) => new(environment.Id, environment.Name);

    public static string ShortId(string id) => ContainerResolver.ShortId(id);

    /// <summary>Forwards a Dockhand job's progress lines to the MCP client, when it asked for progress.</summary>
    public static IProgress<JobProgress>? Forward(IProgress<ProgressNotificationValue>? progress) =>
        progress is null ? null : new JobProgressForwarder(progress);

    private sealed class JobProgressForwarder(IProgress<ProgressNotificationValue> target) : IProgress<JobProgress>
    {
        private int _count;

        public void Report(JobProgress value)
        {
            var message = value.Data.ValueKind switch
            {
                JsonValueKind.String => value.Data.GetString(),
                JsonValueKind.Object when value.Data.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String => m.GetString(),
                JsonValueKind.Undefined or JsonValueKind.Null => null,
                _ => value.Data.GetRawText(),
            };

            if (message is { Length: > 300 })
            {
                message = message[..300] + "…";
            }

            target.Report(new ProgressNotificationValue
            {
                Progress = Interlocked.Increment(ref _count),
                Message = string.IsNullOrEmpty(value.Event) ? message : $"{value.Event}: {message}",
            });
        }
    }
}

public sealed record EnvironmentRef(int Id, string Name);

/// <summary>Updates run without the CLI's confirmation question: the AI app asks the user before calling a destructive tool.</summary>
internal sealed class NoPrompt : IUserPrompt
{
    public static readonly NoPrompt Instance = new();

    public bool CanPrompt => false;

    public Task<bool> ConfirmAsync(string message, CancellationToken cancellationToken = default) => Task.FromResult(false);
}
