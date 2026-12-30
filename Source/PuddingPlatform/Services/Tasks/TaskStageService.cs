using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using static PuddingPlatform.Services.Tasks.StageStorage;

namespace PuddingPlatform.Services.Tasks;

public sealed record StageRoom(WorkspaceTask Task, DispatchPolicyTemplateDto PolicyTemplate, TaskStage[] Stages,
    Dictionary<string, StageChecklistItemDto[]> ChecklistsByStageId, StageSlot[] CrewSlots,
    FleetAgentsSummary FleetSummary, TaskStage? PendingHumanStage, JsonElement[] RecentTimeline);

public interface IStagePool
{
    Task<string> OperatorAsync(string ws, string actor, CancellationToken ct) => Task.FromResult(actor);
    Task<FleetAgentStatus[]> ListAsync(string workspace, string taskId, string user, CancellationToken ct);
    Task<FleetAgentStatus[]> CandidatesAsync(string workspace, string taskId, string user, CancellationToken ct) =>
        ListAsync(workspace, taskId, user, ct);
}

public sealed partial class TaskStageService(IDbContextFactory<PlatformDbContext> factory, IStagePool pool, StageModelRouter router) : ITaskStageActions
{
    internal Task<string> OperatorAsync(string ws, string actor, CancellationToken ct) => pool.OperatorAsync(ws, actor, ct);

    internal static async Task<WorkspaceTaskEntity> Card(PlatformDbContext db, string ws, string id, CancellationToken ct) =>
        await db.WorkspaceTasks.SingleOrDefaultAsync(t => t.WorkspaceId == ws && t.TaskId == id, ct)
        ?? throw new StageException("stage.task_not_found", 404);

    private static void Writable(WorkspaceTaskEntity task)
    {
        if (!TaskTriage.CanDispatch(task)) throw new StageException(TaskTriage.Code, 409);
        if (task.Status is WorkspaceTaskStatus.Closed or WorkspaceTaskStatus.Archived or WorkspaceTaskStatus.Cancelled
            or WorkspaceTaskStatus.Completed or WorkspaceTaskStatus.Failed || task.CurrentGateRunId != null)
            throw new StageException("stage.task_unavailable", 409);
    }

    private static async Task<DispatchPolicyTemplateDto> Policy(PlatformDbContext db, string ws, string? templateId, CancellationToken ct) =>
        (await Templates(db, ws, ct)).SingleOrDefault(t => t.TemplateId == (templateId ?? StagePolicy.Standard))
            ?? throw new StageException("stage.policy_not_found", 404);

    internal static async Task<VerificationRulePackDto[]> Rules(PlatformDbContext db, WorkspaceTaskEntity task,
        DispatchPolicyStepConfigDto step, string user, CancellationToken ct)
    {
        if (step.StageKey != "verify") return [];
        var ids = Read<string[]>(task.VerificationRulePackIdsJson ?? "[]").Concat(step.RulePackIds).Distinct().ToArray();
        if (ids.Length == 0) return [];
        var packs = await Packs(db, task.WorkspaceId, user, ct);
        return ids.Select(id => packs.SingleOrDefault(p => p.PackId == id && p.IsEnabled)
            ?? throw new StageException("stage.rule_pack_unavailable")).ToArray();
    }

    public async Task<StageRoom> RoomAsync(string ws, string id, string user, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        // Shared cache holds table locks until commit. Serialize with writers there:
        // a decision writes stages before the card, while a room reads the card first.
        await db.Database.OpenConnectionAsync(ct);
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        var shared = new SqliteConnectionStringBuilder(connection.ConnectionString).Cache == SqliteCacheMode.Shared;
        await using var tx = connection.BeginTransaction(deferred: !shared);
        await db.Database.UseTransactionAsync(tx, ct);
        var card = await SqliteWorkspaceTaskStore.ReadTaskAsync(connection, tx, ws, id, ct)
            ?? throw new StageException("stage.task_not_found", 404);
        var policy = await Policy(db, ws, card.DispatchPolicyTemplateId, ct);
        var stages = await Stages(db, ws, id, ct);
        var checks = new Dictionary<string, StageChecklistItemDto[]>();
        foreach (var stage in stages) checks[stage.StageId] = await Checks(db, stage.StageId, ct);
        var timeline = await Rows<JsonElement>(db,
            $"SELECT body Value FROM task_stage_verdicts WHERE ws={ws} AND task={id} ORDER BY seq DESC LIMIT 50", ct);
        var slots = await Slots(db, ws, id, ct);
        await tx.CommitAsync(ct);

        var agents = await pool.ListAsync(ws, id, user, ct);
        var idle = agents.Count(a => a.Online && a.Status == "idle");
        var resident = agents.Count(a => a.Lifecycle == "Resident");
        return new(card, policy, stages, checks, slots,
            new(agents.Length, resident, agents.Length - resident, agents.Length - idle, idle),
            stages.FirstOrDefault(s => s.AwaitsHuman), timeline);
    }

    public async Task<object> BatchAsync(string ws, StageActor actor, StageRequest input, CancellationToken ct)
    {
        if (input.TaskIds is not { Length: > 0 and <= 1000 }) throw new StageException("stage.invalid_batch");
        List<StageBatchResult> results = [];
        foreach (var id in input.TaskIds.Distinct())
        {
            try
            {
                var version = await BindAsync(ws, id, actor, input, false, ct);
                results.Add(new(id, true, null, version));
            }
            catch (StageException e) { results.Add(new(id, false, e.Code, null)); }
            catch (TaskStoreException) { results.Add(new(id, false, "stage.invalid_policy", null)); }
        }
        var updatedCount = results.Count(x => x.Updated);
        return new { updatedCount, skippedCount = results.Count - updatedCount, results };
    }

    public async Task<int> BindAsync(string ws, string id, StageActor actor, StageRequest input, bool apply, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var task = await Card(db, ws, id, ct);
        Writable(task);
        if (apply || input.ExpectedTaskVersion.HasValue) Version(input.ExpectedTaskVersion, task.Version);
        var old = await Stages(db, ws, id, ct);
        var template = input.TemplateId ?? input.DispatchPolicyTemplateId ?? task.DispatchPolicyTemplateId ?? StagePolicy.Standard;
        var init = apply || input.InitializeStages == true || old.Any(x => x.TemplateId != template);
        if (input.Priority != null) task.Priority = TaskWireMaps.PriorityFromString(input.Priority.ToLowerInvariant());
        if (input.ExecutionWindow != null) task.ExecutionWindow = TaskWireMaps.ExecutionWindowFromString(input.ExecutionWindow);
        if (input.PreferredAgentId != null) task.PreferredAgentId = input.PreferredAgentId;
        if (input.VerificationRulePackIds != null)
            task.VerificationRulePackIdsJson = Json(input.VerificationRulePackIds.Distinct());
        task.DispatchPolicyTemplateId = template;
        task.AutoDispatchEnabled = input.AutoStart ?? input.AutoDispatchEnabled ??
            (task.AutoDispatchEnabled || !apply && input.DispatchPolicyTemplateId != null);
        await SyncPolicy(db, task, actor.Id, init, input.VerificationRulePackIds != null, ct);
        await Touch(db, task, actor.Id, "task.stage.updated", new { template, initialized = init }, ct);
        await tx.CommitAsync(ct);
        return task.Version;
    }

    // Called in the original task transaction, including mixed PATCH requests.
    internal static async Task SyncPolicy(PlatformDbContext db, WorkspaceTaskEntity task, string owner,
        bool initialize, bool packsChanged, CancellationToken ct)
    {
        var ws = task.WorkspaceId;
        var id = task.TaskId;
        var template = task.DispatchPolicyTemplateId ?? StagePolicy.Standard;
        var old = await Stages(db, ws, id, ct);
        var init = initialize || old.Any(x => x.TemplateId != template);
        if (old.Any(x => x.Status == "running") && (init || packsChanged))
            throw new StageException("stage.agent_busy", 409);
        if (!init && packsChanged && old.Any(x => x.StageKey == "verify" && x.Status is "passed" or "waiting_human" or "verifying"))
            throw new StageException("stage.version_conflict", 409);
        var policy = await Policy(db, ws, template, ct);
        await Rules(db, task, policy.Steps[3], owner, ct);
        if (init)
        {
            await db.Database.ExecuteSqlAsync($"DELETE FROM task_stages WHERE ws={ws} AND task={id}", ct);
            foreach (var step in policy.Steps)
            {
                var stage = new TaskStage(Id(), id, template, step,
                    !step.Enabled ? "skipped" : step.StageKey == "research" ? "ready" : "pending");
                await Save(db, ws, stage, owner, StagePolicy.Checklist(stage.StageKey, await Rules(db, task, step, owner, ct)), ct);
            }
        }
        else if (packsChanged && old.Length > 0)
        {
            var verify = old[3];
            await Save(db, ws, verify with { Version = verify.Version + 1 }, owner,
                StagePolicy.Checklist("verify", await Rules(db, task, verify.Config, owner, ct)), ct);
        }
    }

    internal static async Task SyncPatch(PlatformDbContext db, WorkspaceTaskEntity task, string? actor, bool packsChanged, CancellationToken ct)
    {
        try
        {
            var old = await Stages(db, task.WorkspaceId, task.TaskId, ct);
            await SyncPolicy(db, task, actor ?? task.UpdatedBy ?? task.CreatedBy ?? "",
                old.Length == 0 && task.DispatchPolicyTemplateId != null, packsChanged, ct);
        }
        catch (StageException e)
        {
            throw new TaskStoreException(TaskErrorCode.PolicyInvalid, e.Code, task.TaskId);
        }
    }

    private static async Task Touch(PlatformDbContext db, WorkspaceTaskEntity task, string actor, string name, object data, CancellationToken ct)
    {
        task.Version++;
        task.UpdatedBy = actor;
        task.UpdatedAtUtc = DateTimeOffset.UtcNow;
        await Emit(db, task.WorkspaceId, task.TaskId, name, actor, data, ct);
    }

    public async Task<object> SlotAsync(string ws, string id, StageActor actor, StageRequest input, string? remove, CancellationToken ct)
    {
        var slot = new StageSlot(remove ?? Id(), input.AgentId ?? "", input.Role ?? input.RoleTag ?? "member");
        if (remove == null && !(await pool.ListAsync(ws, id, actor.Id, ct)).Any(a => a.AgentId == slot.AgentId))
            throw new StageException("stage.agent_not_found", 404);
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var task = await Card(db, ws, id, ct);
        Writable(task);
        if (remove != null)
        {
            if (await db.Database.ExecuteSqlAsync($"DELETE FROM task_stage_slots WHERE ws={ws} AND task={id} AND id={remove}", ct) == 0)
                throw new StageException("stage.slot_not_found", 404);
        }
        else await db.Database.ExecuteSqlAsync($"INSERT INTO task_stage_slots VALUES({ws},{id},{slot.SlotId},{Json(slot)})", ct);
        await Touch(db, task, actor.Id, "task.crew.slot_changed", new { slot, removed = remove != null }, ct);
        await tx.CommitAsync(ct);
        return slot;
    }

    public async Task<object> ExecuteAgentAsync(string workspace, string agent, string action, string? taskId,
        StageRequest request, CancellationToken ct)
    {
        if (action == "batch_set_policy") return await BatchAsync(workspace, new(agent), request, ct);
        if (string.IsNullOrEmpty(taskId)) throw new StageException("stage.task_not_found", 404);
        if (action == "stage_list") return await RoomAsync(workspace, taskId, agent, ct);
        if (action == "stage_apply_template") return await BindAsync(workspace, taskId, new(agent), request, true, ct);
        return await ActAsync(workspace, taskId, request.StageId ?? "", new(agent), action, request, ct);
    }
}
