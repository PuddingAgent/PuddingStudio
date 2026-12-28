using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using PuddingCode.Configuration;
using PuddingCode.Platform;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Tasks;
using PuddingPlatform.Services.Scheduling;
using PuddingPlatform.Services.Eventing;

namespace PuddingPlatform.Services.Agents;

public sealed partial class TaskCrewAgentService(WorkspaceAgentFileService files, IServiceScopeFactory scopes,
    IDbContextFactory<PlatformDbContext> factory, IExecutionControlService controls,
    TaskCrewWorktrees trees, ILogger<TaskCrewAgentService> logger, EventOutboxUnitOfWork? outbox = null) : ITaskCrewAgentService
{
    public Task<AgentInstanceManifest?> ReadCallerAsync(string workspace, string id, CancellationToken ct)
        => files.CrewManifestAsync(workspace, id, ct);

    public async Task<bool> CanWriteWorkspaceAsync(string workspace, string actor, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await WorkspaceAccessQuery.FindUserTypeAsync(db, workspace, actor, WorkspaceAccessPolicy.Write, ct) != null;
    }

    private async Task<WorkspaceTaskEntity> RequireTaskAsync(string ws, string task, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.WorkspaceTasks.AsNoTracking().SingleOrDefaultAsync(t => t.WorkspaceId == ws && t.TaskId == task, ct)
            ?? throw new CrewException(CrewError.TaskNotFound);
    }

    private static CrewAgent View(AgentInstanceManifest a) => new(a.AgentInstanceId, a.DisplayName ?? a.AgentInstanceId,
        a.Crew?.RoleTag ?? a.Role ?? "", a.Lifecycle!, a.Crew?.Driver ?? "builtin",
        a.CliModelId ?? a.PreferredModelId, a.IsEnabled, a.ReclaimedAtUtc);

    internal async Task<string> SpawnOwnerAsync(CrewPrincipal who, WorkspaceTask task, string? sourceId, CancellationToken ct)
    {
        // The selected resident supplies execution settings only. Keep its identity and private session separate.
        var source = string.IsNullOrWhiteSpace(sourceId) ? null : sourceId.Trim();
        var result = await SpawnAsync(who, task.TaskId, $"launch-{task.TaskId}", [new CrewWorker
        {
            Name = $"负责人 · {task.Title}", RoleTag = "owner", CloneFromAgentId = source,
            TemplateId = source == null ? "general-assistant" : null, ModelId = task.RequiredModelId,
            WriteScopes = task.WritePlan?.WriteScopes
        }], task.RequiredProviderId == null ? null : new CrewCreationOptions(task.RequiredProviderId, null), ct);
        var owner = result.Spawned.Single();
        if (task.RequiredCapabilityIds.Count > 0 || task.RequiredProviderId != null || task.RequiredModelId != null)
        {
            var row = await RequireTaskAsync(who.WorkspaceId, task.TaskId, ct);
            var agent = await files.GetVisibleAgentAsync(who.WorkspaceId, owner.AgentId, task.TaskId, ct)
                ?? throw new CrewException(CrewError.OwnerUnavailable);
            if (owner.Driver != "builtin")
                agent = agent with { PreferredProviderId = owner.Driver, PreferredModelId = owner.ModelId };
            if (!TaskAgentRouteMatcher.Evaluate(row, agent).Compatible)
                throw new TaskStoreException(TaskErrorCode.PolicyInvalid,
                    "执行者不满足所选模型或能力要求，请更换执行者或调整要求。", task.TaskId);
        }
        return owner.AgentId;
    }

    public Task<CrewSpawnResult> SpawnAsync(CrewPrincipal who, string task, string op, CrewWorker[] workers, CancellationToken ct)
        => SpawnAsync(who, task, op, workers, null, ct);

    internal async Task<CrewSpawnResult> SpawnAsync(CrewPrincipal who, string task, string op, CrewWorker[] workers,
        CrewCreationOptions? options, CancellationToken ct)
    {
        var row = await RequireTaskAsync(who.WorkspaceId, task, ct);
        if (TaskStateMachine.IsTerminal(row.Status)) throw new CrewException(CrewError.TaskEnded);
        var (replay, agents) = await files.CreateCrewAsync(who, task, op, workers, options, ct);
        // Replay repairs a process loss between manifest replacement and the outbox commit.
        await RecordCrewAsync(who, agents, op, ct);
        return new(op, task, replay, agents.Select(View).ToArray());
    }

    private Task RecordCrewAsync(CrewPrincipal who, IEnumerable<AgentInstanceManifest> agents, string? op, CancellationToken ct)
        => (outbox ?? new EventOutboxUnitOfWork(factory)).ExecuteAsync(async (db, _, token) =>
        {
            foreach (var agent in agents)
            {
                var id = agent.AgentInstanceId;
                var when = op == null ? agent.ReclaimedAtUtc!.Value : DateTimeOffset.UtcNow;
                var action = op == null ? "reclaim" : "spawn";
                var eventId = op == null ? $"agent:reclaim:{who.WorkspaceId}:{id}:{when.ToUnixTimeMilliseconds()}"
                    : $"agent:spawn:{who.WorkspaceId}:{op}:{id}";
                await DomainEventOutboxWriter.AppendAsync(db, new(eventId, who.WorkspaceId,
                    op == null ? "agent.reclaimed" : "agent.spawned", $"agent/{id}/{action}", "agent", who.AgentId,
                    agent.BoundTaskId, new() { ["agentId"] = id, ["action"] = action }, when), token);
            }
            return true;
        }, ct);

    public Task<CrewTemplate[]> TemplatesAsync(CrewPrincipal who, string kind, CancellationToken ct)
        => files.CrewTemplatesAsync(who, kind, ct);

    public async Task<CrewAgent[]> ListAsync(string workspace, string task, bool includeReclaimed, CancellationToken ct)
    {
        await RequireTaskAsync(workspace, task, ct);
        return (await files.CrewDirectoryAsync(workspace, ct)).Where(a => a.Lifecycle == "TaskBound" &&
            a.BoundTaskId == task && (includeReclaimed || a.ReclaimedAtUtc == null)).Select(View).ToArray();
    }

    public async Task<CrewReclaimResult> ReclaimAsync(CrewPrincipal who, string? task, string[]? ids, string reason,
        bool force, CancellationToken ct)
    {
        var ws = who.WorkspaceId;
        List<AgentInstanceManifest> targets = [];
        if (task != null)
        {
            await RequireTaskAsync(ws, task, ct);
            targets.AddRange((await files.CrewDirectoryAsync(ws, ct))
                .Where(a => a.Lifecycle == "TaskBound" && a.BoundTaskId == task));
        }
        else
        {
            // Validate the entire selection before sending the first cancellation.
            foreach (var id in ids!.Distinct(StringComparer.Ordinal))
            {
                if (await ReadCallerAsync(ws, id, ct) is not { Lifecycle: "TaskBound", BoundTaskId: { } bound } a)
                    throw new CrewException(CrewError.Forbidden);
                await RequireTaskAsync(ws, bound, ct);
                targets.Add(a);
            }
        }

        List<CrewReclaimed> reclaimed = [];
        List<CrewSkipped> skipped = [];
        foreach (var target in targets)
        {
            var id = target.AgentInstanceId;
            if (!files.TryDrainCrew(id))
            {
                skipped.Add(new(id, "ReclaimInProgress"));
                continue;
            }
            bool restore = false;
            try
            {
                // Stage executors own only their isolated turn. Never use StopAsync or
                // cancel a different assignment, reservation or chat to reclaim one.
                var stageAgent = target.Crew?.StageRunId != null;
                if (stageAgent && target.ReclaimedAtUtc == null && await OccupiedAsync(ws, id, ct))
                {
                    skipped.Add(new(id, "StopUnconfirmed"));
                    continue;
                }
                var current = await files.SetCrewStateAsync(ws, id, true, null, ct);
                if (current.ReclaimedAtUtc != null)
                {
                    await RecordCrewAsync(who, [current], null, ct);
                    skipped.Add(new(id, "AlreadyReclaimed", current.ReclaimedAtUtc));
                    continue;
                }
                restore = !target.IsFrozen;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(force ? 30 : 5));
                string? run = null;
                if (!stageAgent) run = await DrainAsync(who, id, timeout.Token);
                else if (await OccupiedAsync(ws, id, timeout.Token))
                {
                    skipped.Add(new(id, "StopUnconfirmed"));
                    continue;
                }
                var released = await trees.ReleaseAsync(ws, id, ct);
                var saved = await files.SetCrewStateAsync(ws, id, true, DateTimeOffset.UtcNow, ct);
                restore = false;
                await RecordCrewAsync(who, [saved], null, ct);
                reclaimed.Add(new(id, saved.ReclaimedAtUtc!.Value, run, released));
                logger.LogInformation("Reclaimed crew member {Id} by {Manager}, reason: {Reason}", id, who.AgentId, reason);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                skipped.Add(new(id, "StopTimeout"));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Crew member {Id} could not be reclaimed", id);
                skipped.Add(new(id, ex is IOException ? "WorktreeBusy" : "StopUnconfirmed"));
            }
            finally
            {
                try
                {
                    if (restore) await files.SetCrewStateAsync(ws, id, false, null, CancellationToken.None);
                }
                finally { files.EndDrainCrew(id); }
            }
        }
        return new(reclaimed.ToArray(), skipped.ToArray());
    }

    private static IQueryable<ChatExecutionCommandEntity> Live(PlatformDbContext db, string ws, string id)
        => db.ChatExecutionCommands.AsNoTracking().Where(c => c.WorkspaceId == ws && c.AgentInstanceId == id &&
            (c.Status == "pending" || c.Status == "running" || c.Status == "leased" || c.Status == "cancel_requested" ||
             db.ExecutionRuns.Any(r => r.CommandId == c.CommandId && r.CompletedAt == null &&
                 (r.Status == "running" || r.Status == "leased" || r.Status == "cancel_requested"))));

    private async Task<bool> OccupiedAsync(string ws, string id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await Live(db, ws, id).AnyAsync(ct) ||
            await db.TaskAssignmentAttempts.AnyAsync(a => a.WorkspaceId == ws && a.AgentId == id && a.ReleasedAtUtc == null, ct) ||
            await db.AgentExecutionReservations.AnyAsync(r => r.WorkspaceId == ws && r.AgentId == id && r.Status == "active", ct);
    }

    private async Task<string?> DrainAsync(CrewPrincipal who, string id, CancellationToken ct)
    {
        var ws = who.WorkspaceId;
        await using var db = await factory.CreateDbContextAsync(ct);
        var sent = new HashSet<string>();
        string? run = null;
        while (true)
        {
            var active = await Live(db, ws, id).ToListAsync(ct);
            foreach (var command in active)
            {
                run ??= command.RunId;
                if (command.Status != "cancel_requested" && sent.Add(command.CommandId))
                    await controls.SubmitAsync(new(command.SessionId, command.TurnId, ControlMessageKind.CancelRequested,
                        "task_execution_stopped", who.AgentId, 1000), ct);
            }
            if (active.Count == 0) break;
            await Task.Delay(100, ct);
        }

        // StopAsync performs the same version-fenced release of attempts, reservations and outbox as stop_execution.
        var owned = await db.WorkspaceTasks.AsNoTracking().Where(t => t.WorkspaceId == ws &&
            db.TaskAssignmentAttempts.Any(a => a.WorkspaceId == ws && a.TaskId == t.TaskId &&
                a.AgentId == id && a.ReleasedAtUtc == null && a.AttemptId == t.ActiveAssignmentId))
            .Select(t => new { t.TaskId, t.Version }).ToListAsync(ct);
        await using var scope = scopes.CreateAsyncScope();
        foreach (var task in owned)
            await scope.ServiceProvider.GetRequiredService<TaskCommandService>().StopAsync(ws, task.TaskId, task.Version, who.AgentId, ct);
        if (await OccupiedAsync(ws, id, ct))
            throw new InvalidOperationException("仍有运行或指派尚未退出。");
        return run;
    }
}
