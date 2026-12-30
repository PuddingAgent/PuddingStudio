using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using static PuddingPlatform.Services.Tasks.StageStorage;
using static PuddingPlatform.Services.Tasks.TaskStageWrites;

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

public sealed partial class TaskStageService(IDbContextFactory<PlatformDbContext> factory, IStagePool pool, StageModelRouter router, TaskCostGuard? costs = null) : ITaskStageActions
{
    internal Task<string> OperatorAsync(string ws, string actor, CancellationToken ct) => pool.OperatorAsync(ws, actor, ct);

    private static void Writable(WorkspaceTaskEntity task)
    {
        if (!TaskTriage.CanDispatch(task)) throw new StageException(TaskTriage.Code, 409);
        if (task.Status is WorkspaceTaskStatus.Closed or WorkspaceTaskStatus.Archived or WorkspaceTaskStatus.Cancelled
            or WorkspaceTaskStatus.Completed or WorkspaceTaskStatus.Failed || task.CurrentGateRunId != null)
            throw new StageException("stage.task_unavailable", 409);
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
