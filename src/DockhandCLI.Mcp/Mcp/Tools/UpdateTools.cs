using System.ComponentModel;
using DockhandCLI.Core.Models;
using DockhandCLI.Core.Services;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace DockhandCLI.Mcp.Mcp.Tools;

[McpServerToolType]
public sealed class UpdateTools
{
    private static readonly UpdateService Updates = new();

    [McpServerTool(Name = "check_updates", Title = "Check for image updates", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true, UseStructuredContent = true)]
    [Description("""
        Reports which containers have a newer image available. By default this reads Dockhand's last check (fast). With
        fresh=true Dockhand checks every container's registry now, which can take minutes on large environments.
        Statuses: update-available, up-to-date, held (newer image too recent for the minimum release age), newer-tag
        (a newer version tag exists, never applied automatically), pinned-digest, local-image, update-disabled, system,
        error, pending.
        """)]
    public static async Task<UpdateCheckResultSet> CheckUpdates(
        McpCallContext call,
        [Description("Docker environment, by name or numeric id. Omit to check every environment.")] string? environment = null,
        [Description("Run a new check against the registries instead of reading the last one.")] bool fresh = false,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var environments = await ToolSupport.EnvironmentsAsync(call.Api, environment, cancellationToken).ConfigureAwait(false);
        var report = await Updates.CheckAsync(
            call.Api,
            environments,
            fresh ? UpdateCheckMode.Fresh : UpdateCheckMode.Pending,
            _ => ToolSupport.Forward(progress),
            cancellationToken).ConfigureAwait(false);

        return new UpdateCheckResultSet(
            fresh ? "fresh" : "last-check",
            report.Environments.Select(e => new EnvironmentUpdates(
                new EnvironmentRef(e.EnvironmentId, e.EnvironmentName),
                e.Total,
                e.UpdatesFound,
                e.Containers.Select(c => new ContainerUpdate(
                    c.ContainerName.TrimStart('/'), ToolSupport.ShortId(c.ContainerId), c.Image, c.Status, c.NewerVersionTag, c.ReleaseAgeRemainingHours, c.CheckedAt, c.Error)).ToList(),
                e.Error is null ? null : McpToolFilters.ForAgent(e.Error))).ToList());
    }

    [McpServerTool(Name = "update_container", Title = "Update a container", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = true, UseStructuredContent = true)]
    [Description("""
        Recreates one container with the latest image for its current tag (Dockhand pulls the image, then replaces the
        container, keeping its configuration). The container restarts, so confirm with the user first; check_updates
        shows whether an update is available. Never retried automatically.
        """)]
    public static async Task<ContainerUpdateOutcome> UpdateContainer(
        McpCallContext call,
        [Description(ToolSupport.ContainerDescription)] string container,
        [Description(ToolSupport.EnvironmentDescription)] string? environment = null,
        CancellationToken cancellationToken = default)
    {
        var env = await ToolSupport.EnvironmentAsync(call.Api, environment, cancellationToken).ConfigureAwait(false);
        var plan = await Updates.PlanAsync(call.Api, env, container, cancellationToken).ConfigureAwait(false);
        var outcome = await Updates.ApplyAsync(call.Api, plan, dryRun: false, assumeYes: true, NoPrompt.Instance, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        return new ContainerUpdateOutcome(
            ToolSupport.Ref(env),
            plan.Container.Name.TrimStart('/'),
            plan.Container.Image,
            plan.PendingStateKnown ? plan.PendingUpdate?.HasImageUpdate == true : null,
            outcome.Success,
            outcome.Error,
            outcome.Warnings.Select(w => $"{w.Status}: {w.Message}").ToList());
    }
}

/// <param name="Source">"fresh" (checked the registries now) or "last-check" (Dockhand's stored results).</param>
public sealed record UpdateCheckResultSet(string Source, IReadOnlyList<EnvironmentUpdates> Environments);

/// <param name="Error">Why this environment couldn't be checked.</param>
public sealed record EnvironmentUpdates(EnvironmentRef Environment, int? Total, int? UpdatesFound, IReadOnlyList<ContainerUpdate> Containers, string? Error);

/// <param name="ReleaseAgeRemainingHours">For held updates: hours until the new image is old enough to be applied.</param>
public sealed record ContainerUpdate(
    string Container, string Id, string? Image, string Status, string? NewerVersionTag, int? ReleaseAgeRemainingHours, string? CheckedAt, string? Error);

/// <param name="UpdateWasPending">Whether Dockhand's last check had found an update for this container (null if unknown).</param>
/// <param name="Warnings">Dockhand's warnings about the update, e.g. a failed vulnerability scan.</param>
public sealed record ContainerUpdateOutcome(
    EnvironmentRef Environment, string Container, string Image, bool? UpdateWasPending, bool Success, string? Error, IReadOnlyList<string> Warnings);
