using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;
using PuddingCode.Pipelines;
using PuddingCode.Tasks;
using PuddingPipelineDsl;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Tasks;
using PuddingWorkspaceIsolation.Contracts;

namespace PuddingPlatform.Services.Pipelines;

public sealed partial class SqliteTaskPipelineService
{
    internal const string SingleGraph = "authoritative-single";
    private readonly IOptionsMonitor<TaskGateOptions>? _gates;
    private sealed record Slot(string SlotId, bool Required, string RunId, string RevisionId);

    internal static TaskGatePolicy? Policy(TaskGateOptions? options, string workspace, string? id) =>
        options?.Cards.SingleOrDefault(c => c.WorkspaceId == workspace && c.TaskId == id && c.Workflow != null);

    private static TaskPipelineDefinitionRecord Template(string workspace, TaskGatePolicy? policy = null)
    {
        var graph = new PipelineGraphDocument
        {
            GraphId = SingleGraph, WorkspaceId = workspace, Title = "隔离补丁与独立验收", MaxConcurrency = 1,
            DefaultNodeRouteKey = PipelineModelRoutes.InheritWorkspaceDefault,
            DefaultIsolation = new() { Mode = WorkspaceIsolationMode.IsolatePerNode,
                FallbackMode = WorkspaceIsolationMode.IsolatePerNode, BaseBranch = policy?.BaseCommit },
            Nodes = [new() { NodeId = "implement", Title = "实现并送验", PermissionMode = "explicitWrite",
                ExecutorPool = policy?.Workflow?.Relay?.ExecutorPool,
                TargetAgentId = policy?.Workflow?.Relay?.ExecutorPool == null ? policy?.AuthorId : null, Objective = "按任务验收标准在隔离工作树实现补丁与测试。禁止合入或推送。" }]
        };
        if (policy?.Workflow?.Relay is { } relay)
        {
            graph = graph with
            {
                Title = "常驻规划、隔离实现与独立验收",
                Nodes = [new() { NodeId = "plan", Title = "规划", TargetAgentId = relay.PlannerId,
                    Objective = "仅输出 JSON，包含非空字符串 scope、tests、rollback，分别说明范围、可执行测试和回退方案。" },
                    graph.Nodes.Single()],
                Edges = [new() { EdgeId = "plan-implement", FromNodeId = "plan", ToNodeId = "implement" }]
            };
        }
        return new() { GraphId = graph.GraphId, WorkspaceId = workspace, Title = graph.Title,
            RevisionId = Revision(policy), CurrentRevision = 1, DefinitionJson = PipelineDslJson.Serialize(graph),
            Document = graph };
    }

    private const string RelayRevision = "authoritative-relay-v2";
    private static string Revision(TaskGatePolicy? policy) =>
        policy?.Workflow?.Relay == null ? "authoritative-single-v1" : RelayRevision;

    internal static async Task<string> StartTemplateAsync(PlatformDbContext db, WorkspaceTaskEntity task,
        TaskGatePolicy policy, string actor, CancellationToken ct)
    {
        policy.Validate();
        if (task.Status is not (WorkspaceTaskStatus.Ready or WorkspaceTaskStatus.NeedsReview))
            throw new InvalidOperationException("仅待办或待复盘卡可启动单卡验收。");
        var limits = policy.Workflow!;
        if (limits.Deadline <= DateTimeOffset.UtcNow || limits.Deadline > DateTimeOffset.UtcNow.AddDays(7))
            throw new InvalidOperationException("请检查任务截止时间。");
        var request = new StartPipelineRunRequest
        {
            WorkspaceId = task.WorkspaceId, TaskId = task.TaskId, GraphId = SingleGraph, Actor = actor,
            Title = task.Title, InputPayloadJson = GateJson.Serialize(new { task.Description,
                requirements = TaskGateStore.Requirements(task), repositoryPath = policy.Worktree })
        };
        var def = Template(task.WorkspaceId, policy);
        var runId = await InsertRunAsync(db.Database.GetDbConnection(), db.Database.CurrentTransaction!.GetDbTransaction(),
            def, request, ct);
        await BindAsync(db, task.WorkspaceId, task.TaskId, [new("main", true, runId, def.RevisionId)], policy, ct);
        return runId;
    }

    private async Task<string> StartPlanAsync(PlatformDbContext db, StartPipelineRunRequest request, CancellationToken ct)
    {
        var workspace = request.WorkspaceId;
        var id = request.TaskId;
        var command = TaskStartCommand.Manual(request);
        if (await command.ReplayAsync(db, ct) is { } prior)
        {
            if (prior.Digest != command.Digest || prior.Kind != "pipeline")
                throw new InvalidOperationException("启动请求编号已用于不同内容。");
            return prior.Id;
        }
        if (id != null) await TaskStartCommand.RequireAvailableAsync(db, workspace, id, request.ExpectedTaskVersion, ct);
        await CheckTaskDependenciesAsync(db, workspace, id, ct);
        var policy = Policy(_gates?.CurrentValue, workspace, id);
        string result;
        if (policy != null || request.GraphId == SingleGraph)
        {
            if (policy == null || request.GraphId != SingleGraph || request.AdditionalSlots.Count != 0)
                throw new InvalidOperationException("请核对这张卡的单模板策略，不能替换模板或追加执行者。");
            result = await StartTemplateAsync(db, await db.WorkspaceTasks.SingleAsync(t =>
                t.WorkspaceId == workspace && t.TaskId == id, ct), policy, request.Actor, ct);
        }
        else
        {
            PipelineStartSlot[] specs = [new("main", request.GraphId), .. request.AdditionalSlots];
            if (specs.Length > 32 || id == null && specs.Length > 1 ||
                specs.Any(s => string.IsNullOrWhiteSpace(s.SlotId) || s.SlotId.Length > 128 || s.GraphId == SingleGraph)
                || specs.Select(s => s.SlotId).Distinct().Count() != specs.Length)
                throw new InvalidOperationException("运行位置必须有效且不能重复。");
            var slots = new List<Slot>();
            var conn = db.Database.GetDbConnection();
            var tx = db.Database.CurrentTransaction!.GetDbTransaction();
            foreach (var spec in specs)
            {
                var def = await ReadDefinitionAsync(conn, tx, workspace, spec.GraphId, ct)
                    ?? throw new KeyNotFoundException($"找不到工作流 {spec.GraphId}。");
                var run = await InsertRunAsync(conn, tx, def, request with { GraphId = spec.GraphId }, ct);
                slots.Add(new(spec.SlotId, spec.Required, run, def.RevisionId));
            }
            if (id != null) await BindAsync(db, workspace, id, slots, null, ct);
            result = slots[0].RunId;
        }
        await command.RecordAsync(db, "pipeline", result, ct);
        return result;
    }

    private static async Task BindAsync(PlatformDbContext db, string workspace, string id, List<Slot> slots,
        TaskGatePolicy? policy, CancellationToken ct)
    {
        // HG-3 advances delivery_revision on root insertion. Read it after the entire batch.
        var task = await db.WorkspaceTasks.SingleAsync(t => t.WorkspaceId == workspace && t.TaskId == id, ct);
        await db.Entry(task).ReloadAsync(ct);
        var revision = task.DeliveryRevision;
        var previous = await db.Database.SqlQuery<string>($"""
            SELECT slots AS Value FROM task_workflow_plans WHERE workspace_id={workspace} AND task_id={id}
            ORDER BY delivery_revision DESC LIMIT 1
            """).SingleOrDefaultAsync(ct);
        var old = previous == null ? [] : GateJson.Read<Slot[]>(previous);
        if (old.Any(o => o.Required && !slots.Any(s => s.Required && s.SlotId == o.SlotId)))
            throw new PipelineTriggerRejectedException("不能移除已冻结的必需位置。");
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO task_workflow_plans(workspace_id,task_id,delivery_revision,slots,policy_hash,deadline)
            VALUES({workspace},{id},{revision},{GateJson.Serialize(slots)},{policy?.Hash},{policy?.Workflow?.Deadline})
            """, ct);
        foreach (var slot in slots)
        {
            var replaced = old.FirstOrDefault(o => o.SlotId == slot.SlotId)?.RunId;
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO task_workflow_links(workspace_id,task_id,delivery_revision,slot_id,required,run_id,revision_id,replaces_run_id)
                VALUES({workspace},{id},{revision},{slot.SlotId},{slot.Required},{slot.RunId},{slot.RevisionId},{replaced})
                """, ct);
        }
    }
}
