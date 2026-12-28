using PuddingCode.Configuration;
using PuddingCode.Tasks;
using PuddingPlatform.Services.Agents;
using PuddingPlatform.Services.Models;

namespace PuddingPlatform.Services.Tasks;

public sealed record StageTurn(string WorkspaceId, string UserId, TaskStage Stage, string Directory,
    string Prompt, string[] WriteScopes, bool AllowCodeWrite, string? BaseCommit = null);

public interface IStageExecutor
{
    string SourceKind { get; }
    Task<string> RunAsync(StageTurn turn, CancellationToken ct);
}

public sealed class StageInfrastructureException(string reason) : Exception(reason)
{
    public string ReasonCode { get; } = reason;
    public bool Retryable => ReasonCode is "rate_limited" or "insufficient_balance" or "circuit_open"
        or "cli_start_failed" or "no_output_timeout";
}

// Constructed only after comparing HEAD, branch and status at the worktree boundary.
internal sealed class CleanStageFailure(string reason) : Exception(reason);

public interface IStageAgents
{
    Task PrepareAsync(StageTurn turn, CancellationToken ct);
}

public sealed class StageAgents(TaskCrewAgentService crew, CliProviderService providers) : IStageAgents
{
    private static CrewPrincipal Principal(StageTurn turn) =>
        new(turn.WorkspaceId, TaskInstructionEnvelope.FromSystemId, turn.UserId);

    public async Task PrepareAsync(StageTurn turn, CancellationToken ct)
    {
        var stage = turn.Stage;
        var ws = turn.WorkspaceId;
        if (!await crew.CanWriteWorkspaceAsync(ws, turn.UserId, ct)) throw new StageException("stage.operator_unavailable", 403);
        if (stage.TaskBound)
        {
            var driver = stage.SourceKind == "cli" ? (await providers.GetAsync(stage.ProviderId!, ct)).Driver : null;
            var spawned = await crew.SpawnAsync(Principal(turn), stage.TaskId, stage.RunId!,
                [new() { Name = stage.Title, RoleTag = stage.StageKey, ModelId = stage.ModelId, CliDriver = driver,
                    TemplateId = driver == null ? "general-assistant" : null, WriteScopes = turn.WriteScopes }],
                new(stage.ProviderId, stage.Title, stage.RunId, stage.ModelParameters), ct);
            if (spawned.Spawned.Single().AgentId != stage.AgentId) throw new StageException("stage.agent_busy", 409);
        }
        var agent = await crew.ReadCallerAsync(ws, stage.AgentId!, ct);
        if (agent is not { IsEnabled: true, IsFrozen: false, ReclaimedAtUtc: null } ||
            stage.TaskBound && (agent.BoundTaskId != stage.TaskId || agent.Crew?.StageRunId != stage.RunId) ||
            !stage.TaskBound && (agent.Lifecycle is not (null or "Resident") || agent.BoundTaskId != null) ||
            (stage.SourceKind == "cli" ? agent.CliModelId : agent.PreferredModelId) != stage.ModelId ||
            stage.SourceKind == "cli" && !stage.TaskBound && (agent.CliBinding?.InstallationId ?? agent.AgentInstanceId) != stage.ProviderId ||
            (stage.SourceKind == "api" || stage.TaskBound) && agent.PreferredProviderId != stage.ProviderId)
            throw new StageException("stage.agent_busy", 409);
    }

    internal Task<string?> ReleaseAsync(StageTurn turn) => turn.Stage.TaskBound
        ? TryReleaseAsync(crew, Principal(turn), turn.Stage.TaskId, turn.Stage.RunId!, turn.Stage.AgentId!, CancellationToken.None)
        : Task.FromResult<string?>(null);

    internal static async Task<string?> TryReleaseAsync(ITaskCrewAgentService crew, CrewPrincipal principal,
        string task, string run, string id, CancellationToken ct)
    {
        if (WorkspaceAgentFileService.CrewId(principal, task, run, 0) != id) return "OwnershipMismatch";
        var agent = await crew.ReadCallerAsync(principal.WorkspaceId, id, ct);
        if (agent == null) return "ManifestUnavailable";
        if (agent.Lifecycle != "TaskBound" || agent.WorkspaceId != principal.WorkspaceId || agent.AgentInstanceId != id ||
            agent.BoundTaskId != task || agent.Crew?.StageRunId != run) return "OwnershipMismatch";
        // Replay even after the manifest was saved: RecordCrewAsync repairs a missing event.
        var result = await crew.ReclaimAsync(principal, null, [id], "stage_finished", false, ct);
        if (result.Reclaimed.Any(x => x.AgentId == id)) return null;
        var reason = result.Skipped.SingleOrDefault(x => x.AgentId == id)?.Reason;
        return reason == "AlreadyReclaimed" ? null : reason ?? "StopUnconfirmed";
    }
}
