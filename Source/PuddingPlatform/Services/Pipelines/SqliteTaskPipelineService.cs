using PuddingPipelineRouting;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Configuration;
using PuddingCode.Pipelines;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCode.Tasks;
using PuddingCode.Tools;
using PuddingPlatform.Data;
using PuddingPlatform.Services.Tasks;
using PuddingPlatform.Services.Eventing;
using PuddingPipelineDsl;
using PuddingPipelinePolicy;
using PuddingPipelinePolicy.Contracts;
using PuddingWorkspaceIsolation.Contracts;

namespace PuddingPlatform.Services.Pipelines;

internal static class PipelineNodeIds
{
    internal const string Error = "节点 ID 只能包含英文字母、数字、短横线和下划线。";

    internal static bool IsValid(string? id) =>
        !string.IsNullOrEmpty(id) && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    internal static void Validate(PipelineGraphDocument graph)
    {
        if (graph.Nodes.Any(n => !IsValid(n.NodeId))) throw new InvalidOperationException(Error);
    }
}

/// <summary>
/// 统一任务流水线 Control Plane 与持久化执行引擎（ADR-100）。
/// 组合 PuddingPipelinePolicy（纯状态机与五态完成门禁）、PuddingWorkspaceIsolation（Git Worktree / 目录弱隔离）、
/// PuddingPipelineDsl（JSON/JS/C# IR）与 ITaskPipelineNodeAgentRunner（节点子代理与 L2 Checker）。
/// </summary>
public sealed partial class SqliteTaskPipelineService : ITaskPipelineService
{
    // Running is durable, this set is not. A crash must not leave a local check "in flight".
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string Run, string Node, int Attempt), bool>
        _executing = new();

    internal bool IsExecutingLocally(string run, string node, int attempt) =>
        _executing.TryGetValue((run, node, attempt), out var local) && local;

    private readonly IDbContextFactory<PlatformDbContext> _dbFactory;
    private static readonly ActivitySource TriggerActivities = new("PuddingPlatform.PipelineTriggers");
    private readonly int _maxTriggerDepth;
    private readonly IExecutionControlService? _controls;
    private readonly IWorkspaceIsolationManager _isolation;
    private readonly ITaskPipelineNodeAgentRunner _agentRunner;
    private readonly ILogger<SqliteTaskPipelineService> _logger;
    private readonly PuddingDataPaths? _dataPaths;
    private readonly Func<string, string>? _workspaceRootResolver;
    private readonly IWorkspaceProjectRootResolver? _projectRoots;
    private readonly IConfiguration? _configuration;
    private readonly IToolApprovalService? _toolApproval;

    public SqliteTaskPipelineService(
        IDbContextFactory<PlatformDbContext> dbFactory,
        IWorkspaceIsolationManager isolation,
        ITaskPipelineNodeAgentRunner agentRunner,
        ILogger<SqliteTaskPipelineService> logger,
        PuddingDataPaths? dataPaths = null,
        Func<string, string>? workspaceRootResolver = null,
        IWorkspaceProjectRootResolver? projectRoots = null,
        IExecutionControlService? controls = null,
        Microsoft.Extensions.Options.IOptionsMonitor<TaskGateOptions>? gates = null,
        ExecutionBudgets.ExecutionBudgetStore? budgets = null,
        MessageFabricNodeAdapter? relay = null,
        EventDispatchOptions? eventDispatch = null,
        IConfiguration? configuration = null,
        IToolApprovalService? toolApproval = null)
    {
        _dbFactory = dbFactory;
        _isolation = isolation;
        _agentRunner = agentRunner;
        _logger = logger;
        _dataPaths = dataPaths;
        _workspaceRootResolver = workspaceRootResolver;
        _projectRoots = projectRoots;
        _controls = controls;
        _gates = gates;
        _budgets = budgets ?? new(dbFactory);
        _relay = relay;
        _maxTriggerDepth = (eventDispatch ?? new()).MaxTriggerDepth;
        _configuration = configuration;
        _toolApproval = toolApproval;
    }

    // ─── Runs & Lifecycle ─────────────────────────────────────────────────

    public async Task<IReadOnlyList<TaskPipelineRunRecord>> ListRunsAsync(
        string workspaceId,
        string? taskId = null,
        int limit = 50,
        CancellationToken ct = default,
        string? rootSessionId = null)
        => (await ListRunsPageAsync(workspaceId, taskId, limit, 0, ct, rootSessionId)).Items;

    /// <summary>
    /// 运行列表分页。
    /// </summary>
    /// <remarks>
    /// 排序固定为 <c>updated_at DESC, run_id DESC</c>：同刻（毫秒）写入的运行过去没有确定顺序，
    /// 按 offset 翻页时同一行可能在两页重复或漏掉。
    /// <c>total</c> 用与分页完全相同的过滤条件统计，调用方据此判断还有没有下一页，
    /// 不必再靠「返回条数 == limit」去猜。
    /// </remarks>
    public async Task<TaskPipelineRunPage> ListRunsPageAsync(
        string workspaceId,
        string? taskId = null,
        int limit = 50,
        int offset = 0,
        CancellationToken ct = default,
        string? rootSessionId = null)
    {
        var pageLimit = Math.Clamp(limit, 1, 200);
        var pageOffset = Math.Max(0, offset);
        var where = " WHERE workspace_id = $ws";
        if (!string.IsNullOrWhiteSpace(taskId)) where += " AND task_id = $tid";
        if (!string.IsNullOrWhiteSpace(rootSessionId)) where += " AND root_session_id = $session";

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);

        void BindFilters(DbCommand c)
        {
            AddParam(c, "$ws", workspaceId);
            if (!string.IsNullOrWhiteSpace(taskId)) AddParam(c, "$tid", taskId);
            if (!string.IsNullOrWhiteSpace(rootSessionId)) AddParam(c, "$session", rootSessionId);
        }

        int total;
        await using (var count = conn.CreateCommand())
        {
            count.CommandText = "SELECT COUNT(*) FROM pipeline_runs" + where + ";";
            BindFilters(count);
            total = Convert.ToInt32(await count.ExecuteScalarAsync(ct) ?? 0);
        }

        var runIds = new List<string>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT run_id FROM pipeline_runs" + where +
                " ORDER BY updated_at DESC, run_id DESC LIMIT $lim OFFSET $off;";
            BindFilters(cmd);
            AddParam(cmd, "$lim", pageLimit);
            AddParam(cmd, "$off", pageOffset);

            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                runIds.Add(reader.GetString(0));
        }

        var runs = new List<TaskPipelineRunRecord>(runIds.Count);
        foreach (var id in runIds)
        {
            var run = await GetRunInternalAsync(conn, id, ct);
            if (run is not null) runs.Add(run);
        }
        return new TaskPipelineRunPage { Items = runs, Total = total, Offset = pageOffset, Limit = pageLimit };
    }

    public async Task<TaskPipelineRunRecord?> GetRunAsync(string runId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await using var snapshot = ((Microsoft.Data.Sqlite.SqliteConnection)conn).BeginTransaction(deferred: true);
        var run = await GetRunInternalAsync(conn, runId, ct);
        await snapshot.CommitAsync(ct);
        return run;
    }

    public async Task<TaskPipelineRunRecord> StartRunAsync(StartPipelineRunRequest request, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var runId = await StartPlanAsync(db, request, ct);
        await transaction.CommitAsync(ct);
        return (await GetRunInternalAsync(conn, runId, ct))!;
    }

    // Scheduled runs have no linked task or additional slots. Keep graph lookup, node creation and
    // the caller's firing ledger on one SQLite transaction, just like event-triggered runs.
    internal static async Task<string?> StartScheduledRunAsync(
        DbTransaction tx, StartPipelineRunRequest request, CancellationToken ct)
    {
        if (request.GraphId == SingleGraph || request.TaskId != null || request.AdditionalSlots.Count != 0)
            return null;
        var def = await ReadDefinitionAsync(tx.Connection!, tx, request.WorkspaceId, request.GraphId, ct);
        return def == null ? null : await InsertRunAsync(tx.Connection!, tx, def, request, ct);
    }

    private static async Task CheckTaskDependenciesAsync(
        PlatformDbContext db, string workspaceId, string? taskId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(taskId)) return;
        var status = await db.WorkspaceTasks.Where(t => t.WorkspaceId == workspaceId && t.TaskId == taskId)
            .Select(t => (WorkspaceTaskStatus?)t.Status).SingleOrDefaultAsync(ct);
        if (status.HasValue && (TaskStateMachine.IsHistoryOnly(status.Value) || status == WorkspaceTaskStatus.Completed))
            throw new PipelineTriggerRejectedException("任务已结束，不能启动工作流。");
        var evaluation = await TaskDependencyStore.EvaluateInContextAsync(db, workspaceId, taskId, ct)
            ?? throw new KeyNotFoundException("当前工作区找不到关联任务，请刷新看板后重新选择。");
        if (evaluation.State != TaskDependencyEvaluationState.Satisfied)
            throw new PipelineTaskBlockedException(evaluation);
    }

    private static async Task<string> InsertRunAsync(DbConnection conn, DbTransaction tx,
        TaskPipelineDefinitionRecord def, StartPipelineRunRequest request, CancellationToken ct, string? childId = null)
    {
        var now = DateTimeOffset.UtcNow;
        var nowMs = now.ToUnixTimeMilliseconds();
        var runId = childId ?? $"prun_{Guid.NewGuid():N}"[..24];
        var title = string.IsNullOrWhiteSpace(request.Title) ? def.Title : request.Title.Trim();
        var rootSessionId = string.IsNullOrWhiteSpace(request.RootSessionId)
            ? $"ws-{request.WorkspaceId}-main"
            : request.RootSessionId.Trim();

        var doc = def.Document;
        PipelineNodeIds.Validate(doc);
        var router = new PipelinePortRouter(doc);

        var anyAwaitingStart = false;
        var nodeInitialStatuses = new Dictionary<string, PipelineNodeLifecycleStatus>(StringComparer.Ordinal);
        foreach (var node in doc.Nodes)
        {
            PipelineNodeLifecycleStatus initialStatus;
            if (router.IsEntry(node.NodeId))
            {
                initialStatus = PipelineCompletionGateEvaluator.ResolveInitialDispatchStatus(node.ApprovalGateMode);
                if (initialStatus == PipelineNodeLifecycleStatus.AwaitingStartApproval)
                    anyAwaitingStart = true;
            }
            else
            {
                initialStatus = PipelineNodeLifecycleStatus.Pending;
            }
            nodeInitialStatuses[node.NodeId] = initialStatus;
        }

        var initialRunStatus = anyAwaitingStart && !nodeInitialStatuses.Values.Any(s => s == PipelineNodeLifecycleStatus.Ready)
            ? TaskPipelineRunStatus.AwaitingApproval
            : TaskPipelineRunStatus.Active;

        var runDefaultNodeRouteKey = string.IsNullOrWhiteSpace(request.DefaultNodeRouteKey) ? null : request.DefaultNodeRouteKey.Trim();
        var runDefaultCheckerRouteKey = string.IsNullOrWhiteSpace(request.DefaultCheckerRouteKey) ? null : request.DefaultCheckerRouteKey.Trim();
        var effectiveInputPayloadJson = BuildInitialInputPayloadJson(
            request.InputPayloadJson,
            title,
            request.TaskId,
            request.InitialPrompt);

        await using (var insertRun = conn.CreateCommand())
        {
            insertRun.Transaction = tx;
            insertRun.CommandText = """
                INSERT INTO pipeline_runs (
                    run_id, graph_id, revision_id, workspace_id, task_id, root_session_id,
                    title, status, definition_json, input_payload_json, trigger_event_id,
                    default_node_route_key, default_checker_route_key,
                    created_by, created_at, updated_at, trigger_depth, correlation_id)
                VALUES ($rid, $gid, $revId, $ws, $tid, $rsid, $title, $status, $defJson, $input, $tevt, $dnr, $dcr, $by, $cat, $uat, $depth, $chain);
                """;
            AddParam(insertRun, "$rid", runId);
            AddParam(insertRun, "$gid", def.GraphId);
            AddParam(insertRun, "$revId", def.RevisionId);
            AddParam(insertRun, "$ws", request.WorkspaceId);
            AddParam(insertRun, "$tid", request.TaskId);
            AddParam(insertRun, "$rsid", rootSessionId);
            AddParam(insertRun, "$title", title);
            AddParam(insertRun, "$status", (int)initialRunStatus);
            AddParam(insertRun, "$defJson", def.DefinitionJson);
            AddParam(insertRun, "$input", effectiveInputPayloadJson);
            AddParam(insertRun, "$tevt", request.TriggerEventId);
            AddParam(insertRun, "$depth", EventCausationContext.Current?.TriggerDepth ?? 0);
            AddParam(insertRun, "$chain", EventCausationContext.Current?.CorrelationId ?? runId);
            AddParam(insertRun, "$dnr", runDefaultNodeRouteKey);
            AddParam(insertRun, "$dcr", runDefaultCheckerRouteKey);
            AddParam(insertRun, "$by", request.Actor);
            AddParam(insertRun, "$cat", nowMs);
            AddParam(insertRun, "$uat", nowMs);
            await insertRun.ExecuteNonQueryAsync(ct);
        }

        foreach (var node in doc.Nodes)
        {
            var status = nodeInitialStatuses[node.NodeId];
            var subSessionId = $"pipe-{runId}-{node.NodeId}";
            await using var insertNode = conn.CreateCommand();
            insertNode.Transaction = tx;
            insertNode.CommandText = """
                INSERT INTO pipeline_node_runs (
                    run_id, node_id, title, kind, status, approval_gate_mode,
                    attempt, verification_loop_count, consecutive_no_progress_count,
                    sub_session_id, updated_at)
                VALUES ($rid, $nid, $title, $kind, $status, $gate, 1, 0, 0, $ssid, $uat);
                """;
            AddParam(insertNode, "$rid", runId);
            AddParam(insertNode, "$nid", node.NodeId);
            AddParam(insertNode, "$title", node.Title);
            AddParam(insertNode, "$kind", node.Kind);
            AddParam(insertNode, "$status", (int)status);
            AddParam(insertNode, "$gate", (int)node.ApprovalGateMode);
            AddParam(insertNode, "$ssid", subSessionId);
            AddParam(insertNode, "$uat", nowMs);
            await insertNode.ExecuteNonQueryAsync(ct);

            if (!string.IsNullOrWhiteSpace(request.InitialPrompt) && router.IsEntry(node.NodeId))
            {
                await AppendMessageInternalAsync(conn, tx, runId, node.NodeId, "user", request.Actor, request.InitialPrompt, null, null, nowMs, ct);
            }
        }

        await AppendEventInternalAsync(conn, tx, runId, TaskPipelineEventTypes.RunCreated, null, request.Actor,
            $"已启动流水线「{title}」（{doc.Nodes.Count} 个节点）", nowMs, ct);
        return runId;
    }

    public async Task<TaskPipelineRunRecord> PauseRunAsync(string runId, string actor = "user", CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        await ExecAsync(conn, tx, "UPDATE pipeline_runs SET status = $st, updated_at = $uat WHERE run_id = $rid AND status NOT IN ($done,$cancelled,$failed);",
            ct, ("$st", (int)TaskPipelineRunStatus.Paused), ("$uat", nowMs), ("$rid", runId),
            ("$done",(int)TaskPipelineRunStatus.Completed), ("$cancelled",(int)TaskPipelineRunStatus.Cancelled),
            ("$failed",(int)TaskPipelineRunStatus.Failed));
        // 已领取的节点允许完成当前步骤。把执行中的节点直接改回待派发会在恢复时重复执行。
        await ExecAsync(conn, tx, "UPDATE pipeline_node_runs SET status = $paused, updated_at = $uat WHERE run_id = $rid AND status = $ready;",
            ct, ("$paused", (int)PipelineNodeLifecycleStatus.Paused), ("$uat", nowMs), ("$rid", runId),
            ("$ready", (int)PipelineNodeLifecycleStatus.Ready));
        await AppendEventInternalAsync(conn, tx, runId, TaskPipelineEventTypes.RunPaused, null, actor, "流水线已暂停", nowMs, ct);

        await tx.CommitAsync(ct);
        return (await GetRunInternalAsync(conn, runId, ct))!;
    }

    public async Task<TaskPipelineRunRecord> ResumeRunAsync(string runId, string actor = "user", CancellationToken ct = default)
    {
        var run = await GetRunAsync(runId, ct) ?? throw new KeyNotFoundException($"Run '{runId}' not found.");
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        await ExecAsync(conn, tx, "UPDATE pipeline_node_runs SET status = $ready, updated_at = $uat WHERE run_id = $rid AND status = $paused;",
            ct, ("$ready", (int)PipelineNodeLifecycleStatus.Ready), ("$uat", nowMs), ("$rid", runId),
            ("$paused", (int)PipelineNodeLifecycleStatus.Paused));
        await ExecAsync(conn, tx, "UPDATE pipeline_runs SET status = $st, updated_at = $uat WHERE run_id = $rid AND status=$paused;",
            ct, ("$st", (int)TaskPipelineRunStatus.Active), ("$uat", nowMs), ("$rid", runId), ("$paused", (int)TaskPipelineRunStatus.Paused));
        await RecomputeRunStatusInternalAsync(conn, tx, run.Definition, runId, nowMs, ct);
        await AppendEventInternalAsync(conn, tx, runId, TaskPipelineEventTypes.RunResumed, null, actor, "流水线已恢复运行", nowMs, ct);

        await tx.CommitAsync(ct);
        return (await GetRunInternalAsync(conn, runId, ct))!;
    }

    public async Task<TaskPipelineRunRecord> CancelRunAsync(string runId, string actor = "user", CancellationToken ct = default)
    {
        var existing = await GetRunAsync(runId, ct)
            ?? throw new KeyNotFoundException($"Pipeline run '{runId}' not found.");

        // Fence new claims before signalling runners. Never remove the worktree out from under a writer.
        if (existing.Status is TaskPipelineRunStatus.Completed or TaskPipelineRunStatus.Failed)
            throw new InvalidOperationException("工作流已结束，请刷新后重试。");
        if (existing.Status != TaskPipelineRunStatus.Cancelled)
            await PauseRunAsync(runId, actor, ct);
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        // Descendants may own independent runners and leases. Stop them before releasing a parent lease.
        var children = await db.Database.SqlQuery<string>($"""
            SELECT r.run_id AS Value FROM pipeline_child_runs c JOIN pipeline_runs r ON r.run_id=c.child_run_id
            WHERE c.parent_run_id={runId} AND r.workspace_id={existing.WorkspaceId}
              AND r.status NOT IN ({(int)TaskPipelineRunStatus.Completed},{(int)TaskPipelineRunStatus.Failed})
              AND (r.status<>{(int)TaskPipelineRunStatus.Cancelled} OR EXISTS(
                SELECT 1 FROM pipeline_node_runs n WHERE n.run_id=r.run_id AND n.lease_id IS NOT NULL))
            """).ToListAsync(ct);
        foreach (var child in children) await CancelRunAsync(child, actor, ct);
        var conn = await OpenAsync(db, ct);
        if (_controls != null)
        {
            foreach (var (session, turn) in await RunningTurnsAsync(conn, null, existing, ct))
                await _controls.SubmitAsync(new ExecutionControlCommand(session, turn,
                    ControlMessageKind.CancelRequested, "pipeline_stopped", actor, 1000), ct);
        }
        var flights = _flights.Keys.Where(f => f.RunId == runId).ToArray();
        foreach (var flight in flights)
        {
            try { await flight.Source.CancelAsync(); }
            catch (ObjectDisposedException) when (flight.Done.Task.IsCompleted) { }
        }
        try { await Task.WhenAll(flights.Select(f => f.Done.Task)).WaitAsync(TimeSpan.FromSeconds(10), ct); }
        catch (TimeoutException) { throw new InvalidOperationException("正在等待节点停止，请稍后重试。"); }

        await using var tx = await conn.BeginTransactionAsync(ct);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if ((await RunningTurnsAsync(conn, tx, existing, ct)).Count != 0 || _flights.Keys.Any(f => f.RunId == runId))
            throw new InvalidOperationException("仍有执行在运行，请等待节点停止后重试。");
        await ExecAsync(conn, tx, "UPDATE pipeline_runs SET status = $st, updated_at = $uat, completed_at = $uat WHERE run_id = $rid;",
            ct, ("$st", (int)TaskPipelineRunStatus.Cancelled), ("$uat", nowMs), ("$rid", runId));
        await ExecAsync(conn, tx, "UPDATE pipeline_node_runs SET status = $can, updated_at = $uat WHERE run_id = $rid AND status NOT IN ($done, $failed);",
            ct, ("$can", (int)PipelineNodeLifecycleStatus.Cancelled), ("$uat", nowMs), ("$rid", runId),
            ("$done", (int)PipelineNodeLifecycleStatus.Completed), ("$failed", (int)PipelineNodeLifecycleStatus.Failed));
        await AppendEventInternalAsync(conn, tx, runId, TaskPipelineEventTypes.RunCancelled, null, actor, "流水线已取消", nowMs, ct);

        await tx.CommitAsync(ct);
        // A cancelled run with outstanding leases still blocks closing. A retry resumes cleanup.
        var stopped = (await GetRunInternalAsync(conn, runId, ct))!;
        foreach (var node in stopped.Nodes.Where(n => n.LeaseId != null))
        {
            await TryReleaseNodeLeaseAsync(node, removeBranch: false, ct, requireRelease: true);
            await ExecAsync(conn, null, """
                UPDATE pipeline_node_runs SET lease_id=NULL,shared_from_lease_id=NULL
                WHERE run_id=$rid AND node_id=$node AND attempt=$attempt AND lease_id=$lease
                """, ct, ("$rid",runId), ("$node",node.NodeId), ("$attempt",node.Attempt), ("$lease",node.LeaseId));
        }
        return (await GetRunInternalAsync(conn, runId, ct))!;
    }

    private static async Task<List<(string Session, string Turn)>> RunningTurnsAsync(
        DbConnection conn, DbTransaction? tx, TaskPipelineRunRecord run, CancellationToken ct)
    {
        await using var query = conn.CreateCommand();
        query.Transaction = tx;
        query.CommandText = """
            SELECT DISTINCT c.session_id,c.turn_id FROM chat_execution_commands c WHERE c.workspace_id=$ws
              AND c.workflow_node_json IS NOT NULL AND json_extract(c.workflow_node_json,'$.Request.RunId')=$rid
              AND (c.status IN ('pending','running','leased','cancel_requested') OR EXISTS(
                SELECT 1 FROM execution_runs e WHERE e.command_id=c.command_id AND e.completed_at IS NULL
                AND e.status IN ('running','leased','cancel_requested')))
            """;
        AddParam(query, "$ws", run.WorkspaceId);
        AddParam(query, "$rid", run.RunId);
        await using var reader = await query.ExecuteReaderAsync(ct);
        List<(string, string)> turns = [];
        while (await reader.ReadAsync(ct)) turns.Add((reader.GetString(0), reader.GetString(1)));
        return turns;
    }

    public async Task<TaskPipelineRunRecord> RollbackRunToNodeAsync(
        string runId,
        string targetNodeId,
        string? reason = null,
        string actor = "user",
        CancellationToken ct = default)
    {
        var run = await GetRunAsync(runId, ct)
            ?? throw new KeyNotFoundException($"Pipeline run '{runId}' not found.");
        var def = run.Definition
            ?? throw new InvalidOperationException("Pipeline run has no definition.");

        if (!def.Nodes.Any(n => n.NodeId == targetNodeId)) throw new KeyNotFoundException($"Node '{targetNodeId}' not found.");
        if (run.GraphId == SingleGraph)
            throw new InvalidOperationException("单卡模板由平台按本版验收结果控制返修。");
        var resetNodeIds = new PipelinePortRouter(def).ForwardClosure([targetNodeId]);

        await using (var check = await _dbFactory.CreateDbContextAsync(ct))
            await CheckTaskDependenciesAsync(check, run.WorkspaceId, run.TaskId, ct);
        // 释放受影响下游节点的隔离目录/Worktree
        var resetSet = new HashSet<string>(resetNodeIds, StringComparer.Ordinal);
        foreach (var node in run.Nodes.Where(n => resetSet.Contains(n.NodeId)))
            await TryReleaseNodeLeaseAsync(node, removeBranch: false, ct);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        foreach (var nodeId in resetNodeIds)
        {
            await CancelChildRunsAsync(conn, tx, runId, nodeId, nowMs, ct);
            var nodeSpec = def.Nodes.First(n => n.NodeId == nodeId);
            var nextStatus = string.Equals(nodeId, targetNodeId, StringComparison.Ordinal)
                ? PipelineCompletionGateEvaluator.ResolveInitialDispatchStatus(nodeSpec.ApprovalGateMode)
                : PipelineNodeLifecycleStatus.Pending;

            await ExecAsync(conn, tx, """
                UPDATE pipeline_node_runs
                SET status = $st,
                    attempt = attempt + 1,
                    next_eligible_at = NULL,
                    last_verification_reason = NULL,
                    last_verification_summary = NULL,
                    verification_loop_count = 0,
                    consecutive_no_progress_count = 0,
                    last_evidence_fingerprint = NULL,
                    last_question_for_human = NULL,
                    lease_id = NULL,
                    working_directory_path = NULL,
                    git_branch_name = NULL,
                    base_commit_sha = NULL,
                    head_commit_sha = NULL,
                    shared_from_lease_id = NULL,
                    updated_at = $uat
                WHERE run_id = $rid AND node_id = $nid;
                """, ct, ("$st", (int)nextStatus), ("$uat", nowMs), ("$rid", runId), ("$nid", nodeId));

            await ExecAsync(conn, tx, """
                UPDATE pipeline_handoff_envelopes
                SET status = 'superseded', updated_at = $uat
                WHERE run_id = $rid AND from_node_id = $nid;
                """, ct, ("$uat", nowMs), ("$rid", runId), ("$nid", nodeId));
        }

        await RecomputeRunStatusInternalAsync(conn, tx, run.Definition, runId, nowMs, ct);
        await AppendEventInternalAsync(conn, tx, runId, TaskPipelineEventTypes.RunRolledBack, targetNodeId, actor,
            $"已撤回至节点「{targetNodeId}」，重置 {resetNodeIds.Count} 个节点" + (string.IsNullOrWhiteSpace(reason) ? "" : $"：{reason}"),
            nowMs, ct);

        await tx.CommitAsync(ct);
        return (await GetRunInternalAsync(conn, runId, ct))!;
    }

    // ─── Node Approval, Chat Intervention & Handoff ───────────────────────

    // ─── Internal Helpers ─────────────────────────────────────────────────

    private static async Task AppendMessageInternalAsync(
        DbConnection conn,
        DbTransaction tx,
        string runId,
        string nodeId,
        string role,
        string authorId,
        string content,
        string? reasoning,
        string? toolCallsJson,
        long createdAtMs,
        CancellationToken ct)
    {
        await ExecAsync(conn, tx, """
            INSERT INTO pipeline_node_messages (
                message_id, run_id, node_id, role, author_id, content, reasoning, tool_calls_json, created_at)
            VALUES ($mid, $rid, $nid, $role, $aid, $content, $reas, $tc, $cat);
            """, ct,
            ("$mid", $"pmsg_{Guid.NewGuid():N}"[..24]),
            ("$rid", runId),
            ("$nid", nodeId),
            ("$role", role),
            ("$aid", authorId),
            ("$content", content),
            ("$reas", reasoning),
            ("$tc", toolCallsJson),
            ("$cat", createdAtMs));
    }

    private static async Task AppendEventInternalAsync(
        DbConnection conn,
        DbTransaction tx,
        string runId,
        string eventType,
        string? nodeId,
        string actor,
        string summary,
        long occurredAtMs,
        CancellationToken ct)
    {
        long nextSeq = 1;
        await using (var seqCmd = conn.CreateCommand())
        {
            seqCmd.Transaction = tx;
            seqCmd.CommandText = "SELECT COALESCE(MAX(sequence), 0) + 1 FROM pipeline_events WHERE run_id = $rid;";
            AddParam(seqCmd, "$rid", runId);
            var scalar = await seqCmd.ExecuteScalarAsync(ct);
            if (scalar is long l) nextSeq = l;
            else if (scalar is not null && scalar != DBNull.Value) nextSeq = Convert.ToInt64(scalar);
        }

        await ExecAsync(conn, tx, """
            INSERT INTO pipeline_events (event_id, run_id, sequence, event_type, node_id, actor, summary, occurred_at)
            VALUES ($eid, $rid, $seq, $et, $nid, $actor, $sum, $at);
            """, ct,
            ("$eid", $"pevt_{Guid.NewGuid():N}"[..24]),
            ("$rid", runId),
            ("$seq", nextSeq),
            ("$et", eventType),
            ("$nid", nodeId),
            ("$actor", actor),
            ("$sum", summary),
            ("$at", occurredAtMs));
    }

    private static string Truncate(string text, int maxLen)
        => string.IsNullOrEmpty(text) || text.Length <= maxLen ? text : text[..maxLen] + "…";

    private static async Task<DbConnection> OpenAsync(PlatformDbContext db, CancellationToken ct)
    {
        var conn = db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync(ct);
        return conn;
    }

    private static void AddParam(DbCommand cmd, string name, object? value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value ?? DBNull.Value;
        cmd.Parameters.Add(p);
    }

    private static async Task<int> ExecAsync(
        DbConnection conn,
        DbTransaction? tx,
        string sql,
        CancellationToken ct,
        params (string Name, object? Value)[] parameters)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, val) in parameters)
            AddParam(cmd, name, val);
        return await cmd.ExecuteNonQueryAsync(ct);
    }
}
