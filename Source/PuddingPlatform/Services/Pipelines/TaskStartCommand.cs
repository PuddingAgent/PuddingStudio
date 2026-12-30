using Microsoft.EntityFrameworkCore;
using PuddingCode.Goals;
using PuddingCode.Pipelines;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatform.Services.Pipelines;

public sealed class TaskStartConflict(string kind, string id)
    : InvalidOperationException($"任务已有执行归属，请打开已有入口 {kind}/{id}。")
{
    public string Kind => kind;
    public string Id => id;
}

internal sealed record TaskEntry(string Kind, string Id, string? Digest = null);

/// <summary>Both start writers hold the SQLite writer lock from replay to RecordAsync.</summary>
internal sealed record TaskStartCommand(string Workspace, string? TaskId, string Caller, string Request, string Digest)
{
    internal static TaskStartCommand Manual(StartPipelineRunRequest input) =>
        new(input.WorkspaceId, input.TaskId, input.Actor, input.RequestId ?? Guid.NewGuid().ToString("N"),
            GateJson.Hash(GateJson.Serialize(input)));

    internal static TaskStartCommand Automatic(StartGoalFromTaskCommand input) =>
        new(input.WorkspaceId, input.TaskId, "scheduler", input.IdempotencyKey, GateJson.Hash(GateJson.Serialize(new
        {
            input.TaskId, input.ExpectedTaskVersion, input.AgentId, input.ConversationId, input.ExecutionWindow,
            input.ExpectedAgentRoutingFingerprint, input.ExpectedExecutionPlanFingerprint, input.GoalIterationBudget
        })));

    internal async Task<TaskEntry?> ReplayAsync(PlatformDbContext db, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(Request) || Request.Length > 512 || string.IsNullOrWhiteSpace(Caller))
            throw new InvalidOperationException("启动请求编号或调用者无效。");
        return await db.Database.SqlQuery<TaskEntry>($"""
            SELECT kind Kind, execution_id Id, digest Digest FROM task_start_requests
            WHERE workspace_id={Workspace} AND caller_id={Caller} AND request_id={Request}
            """).SingleOrDefaultAsync(ct);
    }

    internal Task RecordAsync(PlatformDbContext db, string kind, string id, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync($"""
            INSERT INTO task_start_requests(workspace_id,caller_id,request_id,task_id,digest,kind,execution_id)
            VALUES({Workspace},{Caller},{Request},{TaskId},{Digest},{kind},{id})
            """, ct);

    internal static Task<bool> HasPipelinesAsync(PlatformDbContext db, CancellationToken ct) =>
        db.Database.SqlQueryRaw<int>("SELECT 1 AS Value FROM sqlite_master WHERE name='pipeline_runs' AND type='table'").AnyAsync(ct);

    internal static async Task<TaskEntry?> OwnerAsync(PlatformDbContext db, WorkspaceTaskEntity task, CancellationToken ct)
    {
        var goal = await db.TaskGoalBindings.Where(b => b.WorkspaceId == task.WorkspaceId && b.TaskId == task.TaskId &&
            b.Status == "active").Select(b => b.GoalRunId).FirstOrDefaultAsync(ct);
        if (goal != null) return new("goal", goal);
        if (task.ActiveAssignmentId != null) return new("assignment", task.ActiveAssignmentId);
        if (task.CurrentGateRunId != null) return new("gate", task.CurrentGateRunId);
        var facts = await TaskConclusionGate.ReadAsync(db, task, ct);
        if (facts.Runs.FirstOrDefault(TaskConclusionGate.NeedsStop) is { } run) return new("pipeline", run.RunId);
        return facts.Busy ? new("task", task.TaskId) : null;
    }

    internal static async Task<WorkspaceTaskEntity> RequireAvailableAsync(PlatformDbContext db, string workspace, string id,
        int? version, CancellationToken ct)
    {
        var task = await db.WorkspaceTasks.SingleOrDefaultAsync(t => t.WorkspaceId == workspace && t.TaskId == id, ct)
            ?? throw new KeyNotFoundException("当前工作区找不到关联任务。");
        if (!TaskTriage.CanDispatch(task)) throw new TaskStartConflict(TaskTriage.Code, id);
        if (await OwnerAsync(db, task, ct) is { } owner) throw new TaskStartConflict(owner.Kind, owner.Id);
        if (version != null && task.Version != version) throw new InvalidOperationException("任务已变化，请刷新后重试。");
        return task;
    }
}
