using PuddingPipelineRouting;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using PuddingCode.Configuration;
using PuddingCode.Pipelines;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCode.Tasks;
using PuddingCode.Tools;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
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

    // ─── Definitions & Templates ──────────────────────────────────────────

    public async Task<IReadOnlyList<TaskPipelineDefinitionRecord>> ListDefinitionsAsync(
        string workspaceId,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        var list = new List<TaskPipelineDefinitionRecord>();

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT graph_id, workspace_id, title, objective, current_revision, revision_id,
                   definition_json, created_by, created_at, updated_at
            FROM pipeline_definitions
            WHERE workspace_id = $ws
            ORDER BY updated_at DESC;
            """;
        AddParam(cmd, "$ws", workspaceId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            list.Add(ReadDefinition(reader));
        if (_gates?.CurrentValue.Cards.Any(c => c.WorkspaceId == workspaceId && c.Workflow != null) == true)
            list.Add(Template(workspaceId));

        return list;
    }

    public async Task<TaskPipelineDefinitionRecord?> GetDefinitionAsync(
        string workspaceId,
        string graphId,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        return await ReadDefinitionAsync(conn, null, workspaceId, graphId, ct);
    }

    private static async Task<TaskPipelineDefinitionRecord?> ReadDefinitionAsync(
        DbConnection conn, DbTransaction? tx, string workspaceId, string graphId, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT graph_id, workspace_id, title, objective, current_revision, revision_id,
                   definition_json, created_by, created_at, updated_at
            FROM pipeline_definitions
            WHERE workspace_id = $ws AND graph_id = $gid;
            """;
        AddParam(cmd, "$ws", workspaceId);
        AddParam(cmd, "$gid", graphId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadDefinition(reader) : null;
    }

    public async Task<TaskPipelineDefinitionRecord> SaveDefinitionFromDslAsync(
        SavePipelineDslRequest request,
        CancellationToken ct = default)
    {
        var compiled = DeclarativeJsPipelineCompiler.Compile(request.Source, request.Language);
        if (!compiled.Success || compiled.Document is null || compiled.NormalizedJson is null)
            throw new InvalidOperationException("工作流定义校验失败：" + string.Join("；", compiled.Errors));

        var doc = compiled.Document with { WorkspaceId = request.WorkspaceId };
        PipelineNodeIds.Validate(doc);
        if (doc.Nodes.Any(n => n.ExecutorPool != null))
            throw new InvalidOperationException("施工队节点请通过任务的受控验收模板启动。");
        if (doc.GraphId == SingleGraph) throw new InvalidOperationException("平台单卡模板不可编辑。");
        var json = PipelineDslJson.Serialize(doc);
        var now = DateTimeOffset.UtcNow;
        var nowMs = now.ToUnixTimeMilliseconds();

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        int existingRev = 0;
        long createdAtMs = nowMs;
        await using (var check = conn.CreateCommand())
        {
            check.Transaction = tx;
            check.CommandText = "SELECT current_revision, created_at FROM pipeline_definitions WHERE workspace_id = $ws AND graph_id = $gid;";
            AddParam(check, "$ws", request.WorkspaceId);
            AddParam(check, "$gid", doc.GraphId);
            await using var reader = await check.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                existingRev = reader.GetInt32(0);
                createdAtMs = reader.GetInt64(1);
            }
        }

        if (request.ExpectedCurrentRevision.HasValue && request.ExpectedCurrentRevision.Value != existingRev)
        {
            throw new InvalidOperationException(
                $"Revision conflict for pipeline '{doc.GraphId}': expected {request.ExpectedCurrentRevision.Value}, actual {existingRev}.");
        }

        // 防止删除定义后再用同名 graphId 新建时与历史 revisions 表的 (workspace_id, graph_id, revision) 唯一键冲突
        int maxHistoricalRev = existingRev;
        await using (var maxRevCmd = conn.CreateCommand())
        {
            maxRevCmd.Transaction = tx;
            maxRevCmd.CommandText = "SELECT COALESCE(MAX(revision), 0) FROM pipeline_definition_revisions WHERE workspace_id = $ws AND graph_id = $gid;";
            AddParam(maxRevCmd, "$ws", request.WorkspaceId);
            AddParam(maxRevCmd, "$gid", doc.GraphId);
            var scalar = await maxRevCmd.ExecuteScalarAsync(ct);
            if (scalar is not null && scalar != DBNull.Value)
                maxHistoricalRev = Math.Max(maxHistoricalRev, Convert.ToInt32(scalar));
        }

        var nextRev = maxHistoricalRev + 1;
        var revId = $"prev_{doc.GraphId}_r{nextRev}_{Guid.NewGuid():N}"[..Math.Min(64, 32 + doc.GraphId.Length)];

        await using (var upsert = conn.CreateCommand())
        {
            upsert.Transaction = tx;
            upsert.CommandText = """
                INSERT INTO pipeline_definitions (
                    graph_id, workspace_id, title, objective, current_revision, revision_id,
                    definition_json, created_by, created_at, updated_at)
                VALUES ($gid, $ws, $title, $obj, $rev, $revId, $json, $by, $cat, $uat)
                ON CONFLICT(workspace_id, graph_id) DO UPDATE SET
                    title = excluded.title,
                    objective = excluded.objective,
                    current_revision = excluded.current_revision,
                    revision_id = excluded.revision_id,
                    definition_json = excluded.definition_json,
                    updated_at = excluded.updated_at;
                """;
            AddParam(upsert, "$gid", doc.GraphId);
            AddParam(upsert, "$ws", request.WorkspaceId);
            AddParam(upsert, "$title", doc.Title);
            AddParam(upsert, "$obj", doc.Objective);
            AddParam(upsert, "$rev", nextRev);
            AddParam(upsert, "$revId", revId);
            AddParam(upsert, "$json", json);
            AddParam(upsert, "$by", request.Actor);
            AddParam(upsert, "$cat", createdAtMs);
            AddParam(upsert, "$uat", nowMs);
            await upsert.ExecuteNonQueryAsync(ct);
        }

        await using (var insertRev = conn.CreateCommand())
        {
            insertRev.Transaction = tx;
            insertRev.CommandText = """
                INSERT INTO pipeline_definition_revisions (
                    revision_id, workspace_id, graph_id, revision, definition_json, created_by, created_at)
                VALUES ($revId, $ws, $gid, $rev, $json, $by, $cat);
                """;
            AddParam(insertRev, "$revId", revId);
            AddParam(insertRev, "$ws", request.WorkspaceId);
            AddParam(insertRev, "$gid", doc.GraphId);
            AddParam(insertRev, "$rev", nextRev);
            AddParam(insertRev, "$json", json);
            AddParam(insertRev, "$by", request.Actor);
            AddParam(insertRev, "$cat", nowMs);
            await insertRev.ExecuteNonQueryAsync(ct);
        }

        // 同步注册定义内声明的触发器
        foreach (var trigger in doc.Triggers)
        {
            await UpsertTriggerInternalAsync(conn, tx, new TaskPipelineTriggerRecord
            {
                TriggerId = trigger.TriggerId,
                WorkspaceId = request.WorkspaceId,
                GraphId = doc.GraphId,
                SourceKind = trigger.SourceKind,
                SourceAdapter = trigger.SourceAdapter,
                EventType = trigger.EventType,
                Filter = trigger.Filter,
                Enabled = trigger.Enabled,
                UpdatedAtUtc = now
            }, ct);
        }

        await tx.CommitAsync(ct);

        return new TaskPipelineDefinitionRecord
        {
            GraphId = doc.GraphId,
            WorkspaceId = request.WorkspaceId,
            Title = doc.Title,
            Objective = doc.Objective,
            CurrentRevision = nextRev,
            RevisionId = revId,
            DefinitionJson = json,
            DefinitionYaml = PipelineYamlConverter.ToYaml(doc),
            Document = doc,
            CreatedBy = request.Actor,
            CreatedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(createdAtMs),
            UpdatedAtUtc = now
        };
    }

    public async Task<bool> DeleteDefinitionAsync(
        string workspaceId,
        string graphId,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var deleted = await ExecAsync(conn, tx,
            "DELETE FROM pipeline_definitions WHERE workspace_id = $ws AND graph_id = $gid;",
            ct, ("$ws", workspaceId), ("$gid", graphId));
        await tx.CommitAsync(ct);
        return deleted > 0;
    }

    public Task<TaskPipelineDefinitionRecord> SeedIssueToCommitTemplateAsync(
        string workspaceId,
        string actor = "system",
        CancellationToken ct = default)
    {
        var doc = WithIssueInputMappings(PipelineBuiltinTemplates.CreateIssueToCommitTemplate(workspaceId));
        return SaveDefinitionFromDslAsync(new SavePipelineDslRequest
        {
            WorkspaceId = workspaceId,
            Source = PipelineDslJson.Serialize(doc),
            Language = "json",
            Actor = actor
        }, ct);
    }

    public Task<TaskPipelineDefinitionRecord> SeedMainAgentDirectTemplateAsync(
        string workspaceId,
        string actor = "system",
        CancellationToken ct = default)
    {
        var doc = PipelineBuiltinTemplates.CreateMainAgentDirectTemplate(workspaceId);
        return SaveDefinitionFromDslAsync(new SavePipelineDslRequest
        {
            WorkspaceId = workspaceId,
            Source = PipelineDslJson.Serialize(doc),
            Language = "json",
            Actor = actor
        }, ct);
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

    public async Task<TaskPipelineRunRecord> UpdateNodeApprovalGateAsync(
        string runId,
        string nodeId,
        PipelineApprovalGateMode mode,
        string actor = "user",
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var affected = await ExecAsync(conn, tx, """
            UPDATE pipeline_node_runs
            SET approval_gate_mode = $mode, updated_at = $uat
            WHERE run_id = $rid AND node_id = $nid;
            """, ct, ("$mode", (int)mode), ("$uat", nowMs), ("$rid", runId), ("$nid", nodeId));
        if (affected == 0)
            throw new KeyNotFoundException($"Node '{nodeId}' not found in run '{runId}'.");

        await AppendEventInternalAsync(conn, tx, runId, TaskPipelineEventTypes.NodeReady, nodeId, actor,
            $"节点「{nodeId}」审批策略切换为 {mode}", nowMs, ct);

        await tx.CommitAsync(ct);
        return (await GetRunInternalAsync(conn, runId, ct))!;
    }

    public Task<TaskPipelineRunRecord> ApproveNodeAsync(
        string runId,
        string nodeId,
        string? note = null,
        string? updatedDownstreamMessage = null,
        string actor = "user",
        CancellationToken ct = default)
        => ApproveNodeCoreAsync(runId, nodeId, note, updatedDownstreamMessage, actor, null, ct);

    private async Task<TaskPipelineRunRecord> ApproveNodeCoreAsync(
        string runId,
        string nodeId,
        string? note,
        string? updatedDownstreamMessage,
        string actor,
        InboxGuard? guardRequest, CancellationToken ct)
    {
        var run = await GetRunAsync(runId, ct)
            ?? throw new KeyNotFoundException($"Pipeline run '{runId}' not found.");
        var node = run.Nodes.FirstOrDefault(n => n.NodeId == nodeId)
            ?? throw new KeyNotFoundException($"Node '{nodeId}' not found in run '{runId}'.");

        if (node.Status is not (PipelineNodeLifecycleStatus.AwaitingStartApproval or PipelineNodeLifecycleStatus.AwaitingHandoffApproval))
            throw new InvalidOperationException($"Node '{nodeId}' is in status '{node.Status}' and does not await approval.");

        if (!string.IsNullOrWhiteSpace(updatedDownstreamMessage)
            && node.Status == PipelineNodeLifecycleStatus.AwaitingHandoffApproval)
        {
            await EditHandoffAsync(new EditPipelineHandoffRequest
            {
                RunId = runId,
                FromNodeId = nodeId,
                DownstreamMessageMarkdown = updatedDownstreamMessage,
                Comment = string.IsNullOrWhiteSpace(note) ? "审批放行时更新下游上下文" : note,
                Actor = actor
            }, ct);
        }

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        if (guardRequest != null) await guardRequest.VerifyAsync(db, tx, ct);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        if (await ExecAsync(conn,tx,"UPDATE pipeline_node_runs SET updated_at=$now WHERE run_id=$rid AND node_id=$id AND attempt=$attempt AND status=$expected",
            ct, ("$now",nowMs), ("$rid",runId), ("$id",nodeId), ("$attempt",node.Attempt), ("$expected",(int)node.Status)) == 0)
            throw new InvalidOperationException("节点审批状态已变化。");
        if (node.Status == PipelineNodeLifecycleStatus.AwaitingStartApproval)
        {
            await ExecAsync(conn, tx, "UPDATE pipeline_node_runs SET status = $st, updated_at = $uat WHERE run_id = $rid AND node_id = $nid;",
                ct, ("$st", (int)PipelineNodeLifecycleStatus.Ready), ("$uat", nowMs), ("$rid", runId), ("$nid", nodeId));
            await AppendEventInternalAsync(conn, tx, runId, TaskPipelineEventTypes.ApprovalGranted, nodeId, actor,
                $"已批准启动节点「{node.Title}」" + (string.IsNullOrWhiteSpace(note) ? "" : $"：{note}"), nowMs, ct);
        }
        else
        {
            var gate = run.Definition?.Nodes.SingleOrDefault(n => n.NodeId == nodeId)?.CompletionGate
                ?? throw new InvalidOperationException("缺少节点门禁定义，不能批准交接。");
            await VerifyHandoffL1Async(conn, tx, node, gate, ct);
            await ExecAsync(conn, tx, "UPDATE pipeline_node_runs SET status = $st, updated_at = $uat WHERE run_id = $rid AND node_id = $nid;",
                ct, ("$st", (int)PipelineNodeLifecycleStatus.Completed), ("$uat", nowMs), ("$rid", runId), ("$nid", nodeId));
            await ExecAsync(conn, tx, "UPDATE pipeline_handoff_envelopes SET status = 'committed', updated_at = $uat WHERE run_id = $rid AND from_node_id = $nid;",
                ct, ("$uat", nowMs), ("$rid", runId), ("$nid", nodeId));
            await AppendEventInternalAsync(conn, tx, runId, TaskPipelineEventTypes.ApprovalGranted, nodeId, actor,
                $"已批准交接节点「{node.Title}」" + (string.IsNullOrWhiteSpace(note) ? "" : $"：{note}"), nowMs, ct);
            await AppendEventInternalAsync(conn, tx, runId, TaskPipelineEventTypes.HandoffCommitted, nodeId, actor,
                $"节点「{node.Title}」交接包已定稿并投递至下游", nowMs, ct);

            if (node.Kind == PipelineNodeKinds.HumanGate)
                await ExecAsync(conn,tx,"UPDATE pipeline_node_attempts SET output_json=$json WHERE run_id=$rid AND node_id=$nid AND attempt=$attempt",ct,
                    ("$rid",runId), ("$nid",nodeId), ("$attempt",node.Attempt),
                    ("$json",JsonSerializer.Serialize(new { decision = "approved", comment = note, editedHandoff = updatedDownstreamMessage })));
            await SettlePortAsync(conn, tx, run.Definition!, runId, nodeId, node.FiredPort ?? "completed", nowMs, ct);
        }

        await RecomputeRunStatusInternalAsync(conn, tx, run.Definition, runId, nowMs, ct);
        await tx.CommitAsync(ct);
        var approvedRun = (await GetRunInternalAsync(conn, runId, ct))!;
        if (node.Status == PipelineNodeLifecycleStatus.AwaitingHandoffApproval && run.Definition is not null)
        {
            var spec = run.Definition.Nodes.FirstOrDefault(n => n.NodeId == nodeId);
            if (spec is not null && spec.Hooks.Count > 0)
            {
                await ExecuteNodeHooksAsync(approvedRun, spec, "onCompleted", actor, ct);
                return (await GetRunAsync(runId, ct))!;
            }
        }
        return approvedRun;
    }

    public Task<TaskPipelineRunRecord> RejectNodeAsync(
        string runId,
        string nodeId,
        string reason,
        string actor = "user",
        CancellationToken ct = default)
        => RejectNodeCoreAsync(runId, nodeId, reason, actor, null, ct);

    private async Task<TaskPipelineRunRecord> RejectNodeCoreAsync(
        string runId,
        string nodeId,
        string reason,
        string actor,
        InboxGuard? guardRequest, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(reason))
            throw new ArgumentException("Rejection reason is required.", nameof(reason));

        var currentRun = await GetRunAsync(runId, ct)
            ?? throw new KeyNotFoundException($"Pipeline run '{runId}' not found.");
        var def = currentRun.Definition;
        var nodeSpec = def?.Nodes.FirstOrDefault(n => n.NodeId == nodeId);
        var source = currentRun.Nodes.FirstOrDefault(n => n.NodeId == nodeId)
            ?? throw new KeyNotFoundException($"Node '{nodeId}' not found.");
        if (source.Status is not (PipelineNodeLifecycleStatus.AwaitingStartApproval or PipelineNodeLifecycleStatus.AwaitingHandoffApproval))
            throw new InvalidOperationException("节点当前未等待审批。");

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        if (guardRequest != null) await guardRequest.VerifyAsync(db, tx, ct);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (await ExecAsync(conn,tx,"UPDATE pipeline_node_runs SET updated_at=$now WHERE run_id=$rid AND node_id=$nid AND attempt=$attempt AND status=$expected",
            ct, ("$now",nowMs), ("$rid",runId), ("$nid",nodeId), ("$attempt",source.Attempt), ("$expected",(int)source.Status)) == 0)
            throw new InvalidOperationException("节点审批状态已变化。");
        if (def is not null && def.Edges.Any(e => e.FromNodeId == nodeId && string.Equals(e.EffectiveSourcePort, "rejected", StringComparison.OrdinalIgnoreCase)))
        {
            await ExecAsync(conn,tx,"""
                INSERT INTO pipeline_node_attempts(run_id,node_id,attempt,fired_port,output_json,finished_at)
                VALUES($rid,$nid,$attempt,'rejected',$json,$now)
                ON CONFLICT(run_id,node_id,attempt) DO UPDATE SET fired_port='rejected',output_json=$json,finished_at=$now;
                UPDATE pipeline_node_runs SET status=$done WHERE run_id=$rid AND node_id=$nid;
                """,ct, ("$rid",runId), ("$nid",nodeId), ("$attempt",source.Attempt), ("$now",nowMs),
                ("$json",JsonSerializer.Serialize(new { decision = "rejected", comment = reason })), ("$done",(int)PipelineNodeLifecycleStatus.Completed));
            await SettlePortAsync(conn,tx,def,runId,nodeId,"rejected",nowMs,ct);
            foreach (var target in def.Edges.Where(e => e.FromNodeId == nodeId && string.Equals(e.EffectiveSourcePort,"rejected",StringComparison.OrdinalIgnoreCase)))
                await AppendMessageInternalAsync(conn,tx,runId,target.ToNodeId,"steering",actor,reason,null,null,nowMs,ct);
            await RecomputeRunStatusInternalAsync(conn,tx,def,runId,nowMs,ct);
            await tx.CommitAsync(ct);
            if (nodeSpec is not null) await ExecuteNodeHooksAsync(currentRun,nodeSpec,"onRejected",actor,ct);
            return (await GetRunAsync(runId,ct))!;
        }

        await AppendMessageInternalAsync(conn, tx, runId, nodeId, "steering", actor,
            $"【审批打回意见】{reason.Trim()}", null, null, nowMs, ct);
        await ExecAsync(conn, tx, """
            UPDATE pipeline_node_runs
            SET status = $ready,
                verification_loop_count = 0,
                consecutive_no_progress_count = 0,
                last_question_for_human = NULL,
                updated_at = $uat
            WHERE run_id = $rid AND node_id = $nid;
            """, ct, ("$ready", (int)PipelineNodeLifecycleStatus.Ready), ("$uat", nowMs), ("$rid", runId), ("$nid", nodeId));
        await AppendEventInternalAsync(conn, tx, runId, TaskPipelineEventTypes.ApprovalRejected, nodeId, actor,
            $"节点「{nodeId}」已被打回重做：{reason.Trim()}", nowMs, ct);
        await RecomputeRunStatusInternalAsync(conn, tx, def, runId, nowMs, ct);

        await tx.CommitAsync(ct);
        var updatedRun = (await GetRunInternalAsync(conn, runId, ct))!;
        if (nodeSpec is not null && nodeSpec.Hooks.Count > 0)
        {
            await ExecuteNodeHooksAsync(updatedRun, nodeSpec, "onRejected", actor, ct);
            return (await GetRunAsync(runId, ct))!;
        }
        return updatedRun;
    }

    public async Task<TaskPipelineRunRecord> EscalateNodeToMainAgentAsync(
        string runId,
        string nodeId,
        string? reason = null,
        string actor = "user",
        CancellationToken ct = default)
    {
        var run = await GetRunAsync(runId, ct)
            ?? throw new KeyNotFoundException($"Pipeline run '{runId}' not found.");
        var def = run.Definition;
        if (run.GraphId == SingleGraph && run.RevisionId == RelayRevision)
            throw new InvalidOperationException("接力模板只允许策略指定的执行者。");
        var note = string.IsNullOrWhiteSpace(reason) ? "由人工手动升级交由主代理接管处理" : reason.Trim();

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        // 若工作流中配置了 mainAgent 兜底节点（或任意 mainAgent 节点），优先激活该节点接管
        var mainNode = def?.Nodes.FirstOrDefault(n =>
            string.Equals(n.Kind, PipelineNodeKinds.MainAgent, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(n.NodeId, nodeId, StringComparison.Ordinal));

        if (mainNode is not null)
        {
            await ExecAsync(conn, tx, "UPDATE pipeline_node_runs SET status = $st, updated_at = $uat WHERE run_id = $rid AND node_id = $nid;",
                ct, ("$st", (int)PipelineNodeLifecycleStatus.Paused), ("$uat", nowMs), ("$rid", runId), ("$nid", nodeId));
            await ExecAsync(conn, tx, "UPDATE pipeline_node_runs SET status = $st, updated_at = $uat WHERE run_id = $rid AND node_id = $nid;",
                ct, ("$st", (int)PipelineNodeLifecycleStatus.Ready), ("$uat", nowMs), ("$rid", runId), ("$nid", mainNode.NodeId));
            await AppendMessageInternalAsync(conn, tx, runId, mainNode.NodeId, "steering", actor,
                $"【来自节点「{nodeId}」的主代理接管请求】{note}", null, null, nowMs, ct);
            await AppendEventInternalAsync(conn, tx, runId, TaskPipelineEventTypes.EscalatedToMainAgent, nodeId, actor,
                $"已将节点「{nodeId}」升级路由至主代理节点「{mainNode.Title}」：{note}", nowMs, ct);
        }
        else
        {
            // 无独立主代理节点时，将当前节点切为 mainAgent 执行模式并唤醒重跑
            await ExecAsync(conn, tx, "UPDATE pipeline_node_runs SET kind = $kind, status = $st, last_question_for_human = NULL, updated_at = $uat WHERE run_id = $rid AND node_id = $nid;",
                ct, ("$kind", PipelineNodeKinds.MainAgent), ("$st", (int)PipelineNodeLifecycleStatus.Ready), ("$uat", nowMs), ("$rid", runId), ("$nid", nodeId));
            await AppendMessageInternalAsync(conn, tx, runId, nodeId, "steering", actor,
                $"【主代理接管指令】{note}", null, null, nowMs, ct);
            await AppendEventInternalAsync(conn, tx, runId, TaskPipelineEventTypes.EscalatedToMainAgent, nodeId, actor,
                $"节点「{nodeId}」已切换为主代理接管模式：{note}", nowMs, ct);
        }

        await RecomputeRunStatusInternalAsync(conn, tx, def, runId, nowMs, ct);
        await tx.CommitAsync(ct);
        return (await GetRunInternalAsync(conn, runId, ct))!;
    }

    public Task<TaskPipelineRunRecord> SendMessageToNodeAgentAsync(
        string runId,
        string nodeId,
        string content,
        bool resumeIfWaiting = true,
        string actor = "user",
        string role = "user",
        CancellationToken ct = default)
        => SendMessageToNodeAgentCoreAsync(runId, nodeId, content, resumeIfWaiting, actor, role, null, ct);

    private async Task<TaskPipelineRunRecord> SendMessageToNodeAgentCoreAsync(
        string runId,
        string nodeId,
        string content,
        bool resumeIfWaiting,
        string actor,
        string role,
        InboxGuard? guardRequest, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(content))
            throw new ArgumentException("Message content cannot be empty.", nameof(content));

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        if (guardRequest != null) await guardRequest.VerifyAsync(db, tx, ct);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        await using (var guard = conn.CreateCommand())
        {
            guard.Transaction = tx;
            guard.CommandText = "SELECT 1 FROM pipeline_runs WHERE run_id=$run AND graph_id=$graph AND revision_id=$relay";
            AddParam(guard, "$run", runId);
            AddParam(guard, "$graph", SingleGraph);
            AddParam(guard, "$relay", RelayRevision);
            if (await guard.ExecuteScalarAsync(ct) != null)
                throw new InvalidOperationException("接力节点只接受已登记的交付与验收回执。");
        }
        await AppendMessageInternalAsync(conn, tx, runId, nodeId, role, actor, content.Trim(), null, null, nowMs, ct);

        if (resumeIfWaiting)
        {
            // A restart can leave the next loop's operation already consumed, before its
            // verification was persisted. Keep the workspace and history, but fence that
            // command with a new attempt. Earlier, settled loops are ordinary conversation.
            await ExecAsync(conn, tx, """
                UPDATE pipeline_node_runs AS n
                SET status = $ready,
                    attempt = attempt + CASE WHEN EXISTS (
                        SELECT 1 FROM pipeline_edge_decisions e
                        WHERE e.run_id=n.run_id AND e.from_node_id=n.node_id AND e.attempt=n.attempt
                    ) OR EXISTS (
                        SELECT 1 FROM chat_execution_commands c
                        WHERE c.session_id=n.sub_session_id AND c.workflow_node_json IS NOT NULL
                          AND c.workspace_id=(SELECT workspace_id FROM pipeline_runs WHERE run_id=n.run_id)
                          AND (c.status IN ('succeeded','failed','cancelled') OR c.workflow_started_run_id IS NOT NULL)
                          AND json_extract(c.workflow_node_json,'$.Request.RunId')=n.run_id
                          AND json_extract(c.workflow_node_json,'$.Request.Node.NodeId')=n.node_id
                          AND json_extract(c.workflow_node_json,'$.Request.Attempt')=n.attempt
                          AND json_extract(c.workflow_node_json,'$.Request.LoopIndex')=n.verification_loop_count+1
                    ) THEN 1 ELSE 0 END,
                    last_question_for_human = NULL,
                    consecutive_no_progress_count = 0,
                    updated_at = $uat
                WHERE run_id = $rid AND node_id = $nid
                  AND status IN ($awaitHuman, $paused, $failed, $deferred);
                """, ct,
                ("$ready", (int)PipelineNodeLifecycleStatus.Ready),
                ("$uat", nowMs),
                ("$rid", runId),
                ("$nid", nodeId),
                ("$awaitHuman", (int)PipelineNodeLifecycleStatus.AwaitingHumanInput),
                ("$paused", (int)PipelineNodeLifecycleStatus.Paused),
                ("$failed", (int)PipelineNodeLifecycleStatus.Failed),
                ("$deferred", (int)PipelineNodeLifecycleStatus.Deferred));
        }

        await AppendEventInternalAsync(conn, tx, runId, TaskPipelineEventTypes.NodeHumanIntervened, nodeId, actor,
            $"向节点「{nodeId}」子代理发送消息" + (resumeIfWaiting ? "并恢复推进" : ""), nowMs, ct);
        var sendRun = await GetRunInternalAsync(conn, runId, ct);
        await RecomputeRunStatusInternalAsync(conn, tx, sendRun?.Definition, runId, nowMs, ct);

        await tx.CommitAsync(ct);
        return (await GetRunInternalAsync(conn, runId, ct))!;
    }

    public async Task<TaskPipelineHandoffRecord> EditHandoffAsync(
        EditPipelineHandoffRequest request,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        string? handoffId = null;
        int currentVersion = 0;
        string existingSummary = string.Empty;
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                SELECT handoff_id, version, summary_markdown,
                    EXISTS(SELECT 1 FROM pipeline_verification_waits WHERE wait_id=handoff_id)
                FROM pipeline_handoff_envelopes WHERE run_id = $rid AND from_node_id = $nid;
                """;
            AddParam(cmd, "$rid", request.RunId);
            AddParam(cmd, "$nid", request.FromNodeId);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                if (reader.GetBoolean(3)) throw new InvalidOperationException("已验收的交接不可编辑。");
                handoffId = reader.GetString(0);
                currentVersion = reader.GetInt32(1);
                existingSummary = reader.GetString(2);
            }
        }

        if (handoffId is null)
            throw new KeyNotFoundException($"Handoff envelope for node '{request.FromNodeId}' in run '{request.RunId}' not found.");

        if (request.ExpectedVersion.HasValue && request.ExpectedVersion.Value != currentVersion)
            throw new InvalidOperationException($"Handoff version conflict: expected {request.ExpectedVersion.Value}, actual {currentVersion}.");

        var nextVersion = currentVersion + 1;
        var summary = string.IsNullOrWhiteSpace(request.SummaryMarkdown) ? existingSummary : request.SummaryMarkdown.Trim();
        var mode = string.Equals(request.DownstreamContextMode, "replace", StringComparison.OrdinalIgnoreCase) ? "replace" : "append";

        await ExecAsync(conn, tx, """
            UPDATE pipeline_handoff_envelopes
            SET version = $ver,
                summary_markdown = $sum,
                downstream_context_mode = $mode,
                downstream_message_md = $msg,
                edited_by = $by,
                updated_at = $uat
            WHERE handoff_id = $hid;
            """, ct,
            ("$ver", nextVersion),
            ("$sum", summary),
            ("$mode", mode),
            ("$msg", request.DownstreamMessageMarkdown ?? string.Empty),
            ("$by", request.Actor),
            ("$uat", nowMs),
            ("$hid", handoffId));

        await ExecAsync(conn, tx, """
            INSERT INTO pipeline_handoff_revisions (
                handoff_id, version, edited_by, downstream_context_mode, message_markdown, comment, created_at)
            VALUES ($hid, $ver, $by, $mode, $msg, $cmt, $cat);
            """, ct,
            ("$hid", handoffId),
            ("$ver", nextVersion),
            ("$by", request.Actor),
            ("$mode", mode),
            ("$msg", request.DownstreamMessageMarkdown ?? string.Empty),
            ("$cmt", request.Comment),
            ("$cat", nowMs));

        await AppendEventInternalAsync(conn, tx, request.RunId, TaskPipelineEventTypes.HandoffRevised, request.FromNodeId, request.Actor,
            $"已更新节点「{request.FromNodeId}」交接包（v{nextVersion}）", nowMs, ct);

        await tx.CommitAsync(ct);

        var run = (await GetRunInternalAsync(conn, request.RunId, ct))!;
        return run.Handoffs.First(h => h.HandoffId == handoffId);
    }

    // ─── Core Execution Step (Isolation + SubAgent + L1/L2 Gate Loop) ────

    private sealed record Flight(string RunId, CancellationTokenSource Source, TaskCompletionSource Done);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Flight, byte> _flights = new();

    public async Task<bool> ExecuteNextReadyNodeAsync(string runId, CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var flight = new Flight(runId, linked, new(TaskCreationOptions.RunContinuationsAsynchronously));
        _flights.TryAdd(flight, 0);
        try { return await ExecuteNextAsync(runId, linked.Token); }
        catch (OperationCanceledException) when (linked.IsCancellationRequested && !ct.IsCancellationRequested) { return false; }
        finally
        {
            _flights.TryRemove(flight, out _);
            flight.Done.TrySetResult();
        }
    }

    private async Task<bool> ExecuteNextAsync(string runId, CancellationToken ct)
    {
        var run = await GetRunAsync(runId, ct);
        if (run?.Definition is null || run.Status != TaskPipelineRunStatus.Active)
            return false;

        using var cause = EventCausationContext.Push(run.CorrelationId ?? run.RunId,
            run.TriggerEventId ?? run.RunId, run.TriggerDepth, run.GraphId);
        var candidate = await ClaimReadyNodeAsync(run, ct);
        if (candidate is null)
            return false;

        var nodeSpec = run.Definition.Nodes.First(n => n.NodeId == candidate.NodeId);
        WorkspaceIsolationLease? lease = null;
        try
        {
            lease = await EnsureNodeLeaseAsync(run, candidate, nodeSpec, ct);
            if (!await UpdateNodeRunningStateAsync(run, candidate, lease, ct)) return false;
            if (run.RevisionId == RelayRevision && run.GraphId == SingleGraph) return true;
        }
        catch (GateIssue issue) when (issue.Message == "workflow_crew_busy")
        {
            if (lease != null && lease.LeaseId != candidate.LeaseId)
                await _isolation.ReleaseAsync(lease, removeBranch: true, ct);
            await ReleaseClaimAsync(runId, candidate);
            return false;
        }
        catch (GateIssue issue) when (run.GraphId == SingleGraph && run.RevisionId == RelayRevision)
        {
            await FailRelayAsync(runId, candidate.NodeId, candidate.Attempt, issue.Message, null, ct);
            if (lease != null && lease.LeaseId != candidate.LeaseId)
                await _isolation.ReleaseAsync(lease, removeBranch: false, ct);
            return true;
        }
        catch
        {
            await ReleaseClaimAsync(runId, candidate);
            throw;
        }
        try
        {
            _executing[(runId, candidate.NodeId, candidate.Attempt)] = true;
            return await ExecuteClaimedNodeAsync(run, candidate, nodeSpec, lease, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var failure = new PipelineVerificationOutcome
            {
                FinalDecision = PipelineVerificationDecision.Abort, NextNodeStatus = PipelineNodeLifecycleStatus.Failed,
                ReasonCode = "component.execution_failed", Summary = ex.Message
            };
            var settled = await PersistVerificationAndTransitionAsync(run, nodeSpec, lease, new WorkspaceIsolationSnapshot { LeaseId = lease.LeaseId, EffectiveMode = lease.EffectiveMode, EvidenceFingerprint = "error" },
                ex.Message, 1, 0, "error", [], failure, ct);
            if (settled is not null) await ExecuteNodeHooksAsync(run, nodeSpec, "onFailed", "system", ct);
            return settled is not null;
        }
        finally
        {
            _executing.TryRemove((runId, candidate.NodeId, candidate.Attempt), out _);
        }
    }

    private async Task ReleaseClaimAsync(string runId, TaskPipelineNodeRunRecord node)
    {
        var ct = CancellationToken.None;
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await ExecAsync(conn, null, """
            UPDATE pipeline_node_runs SET status=$next,updated_at=$now
            WHERE run_id=$rid AND node_id=$nid AND attempt=$attempt AND status=$claimed;
            """, ct, ("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), ("$next", (int)node.Status),
            ("$rid", runId), ("$nid", node.NodeId), ("$attempt", node.Attempt), ("$claimed", (int)PipelineNodeLifecycleStatus.Claimed));
    }

    private async Task<bool> ExecuteClaimedNodeAsync(TaskPipelineRunRecord run, TaskPipelineNodeRunRecord candidate,
        PipelineNodeSpec nodeSpec, WorkspaceIsolationLease lease, CancellationToken ct)
    {
        var runId = run.RunId;
        var effectiveGate = candidate.ApprovalGateMode;
        if (run.GraphId == SingleGraph) return await ExecuteSingleAsync(run, candidate, lease, ct);
        if (candidate.LastVerificationReason != "workflow.waiting")
            await ExecuteNodeHooksAsync(run, nodeSpec, "onEnter", "system", ct);

        if (nodeSpec.Kind.Equals(PipelineNodeKinds.Workflow, StringComparison.OrdinalIgnoreCase))
            return await ExecuteWorkflowCallAsync(run, candidate, nodeSpec, lease, ct);

        // 2.5 人工关卡（humanGate）直接生成待审交接包并暂停等待人工审批
        if (string.Equals(nodeSpec.Kind, PipelineNodeKinds.HumanGate, StringComparison.OrdinalIgnoreCase))
        {
            var gateOutcome = new PipelineVerificationOutcome
            {
                FinalDecision = PipelineVerificationDecision.Handoff,
                NextNodeStatus = PipelineNodeLifecycleStatus.AwaitingHandoffApproval,
                ShouldContinueLoop = false,
                ReasonCode = "human_gate.awaiting_approval",
                Summary = $"到达人工审批关卡「{nodeSpec.Title}」，等待人工审阅并决定放行或打回。"
            };
            var gateSnap = await _isolation.CaptureSnapshotAsync(lease, commitChanges: false, null, ct);
            await PersistVerificationAndTransitionAsync(
                run, nodeSpec, lease, gateSnap,
                $"已到达人工审批关卡「{nodeSpec.Title}」：{nodeSpec.Objective}",
                loopCount: 1, noProgress: 0, evidenceFingerprint: "human_gate",
                l1Results: Array.Empty<PipelineL1CheckResult>(), outcome: gateOutcome, ct);
            return true;
        }

        // 2.6 自定义事件发射节点（eventEmit）
        if (string.Equals(nodeSpec.Kind, PipelineNodeKinds.EventEmit, StringComparison.OrdinalIgnoreCase))
        {
            var emitType = string.IsNullOrWhiteSpace(nodeSpec.EmitEventType) ? $"workflow.{nodeSpec.NodeId}.emitted" : nodeSpec.EmitEventType.Trim();
            await DispatchStartAsync(run, new PipelineTriggerEventEnvelope
            {
                SourceKind = PipelineTriggerSourceKind.InternalDomain,
                SourceAdapter = "workflow_event_emit",
                EventType = emitType,
                WorkspaceId = run.WorkspaceId,
                IdempotencyKey = $"emit:{run.RunId}:{nodeSpec.NodeId}:a{candidate.Attempt}",
                ActorKind = "workflow",
                ActorId = run.RunId,
                TaskId = run.TaskId,
                PayloadJson = run.InputPayloadJson
            }, ct);
            var emitSnap = await _isolation.CaptureSnapshotAsync(lease, commitChanges: false, null, ct);
            var emitOutcome = new PipelineVerificationOutcome
            {
                FinalDecision = PipelineVerificationDecision.Handoff,
                NextNodeStatus = PipelineNodeLifecycleStatus.Completed,
                ShouldContinueLoop = false,
                ReasonCode = "event_emit.dispatched",
                Summary = $"已向事件总线发射自定义事件 `{emitType}`。"
            };
            var settlement = await PersistVerificationAndTransitionAsync(
                run, nodeSpec, lease, emitSnap,
                $"已发射自定义事件 `{emitType}`。",
                loopCount: 1, noProgress: 0, evidenceFingerprint: $"emit:{emitType}",
                l1Results: Array.Empty<PipelineL1CheckResult>(), outcome: emitOutcome, ct);
            if (settlement is not null)
                await ExecuteNodeHooksAsync(run, nodeSpec, settlement.NextNodeStatus == PipelineNodeLifecycleStatus.Completed
                    ? "onCompleted" : "onFailed", "system", ct);
            return true;
        }

        // 2.7 Jev 算子组件（classifier 分类器 / scorer 打分器 / judge 判断器）
        if (nodeSpec.Kind.Equals(PipelineNodeKinds.Classifier, StringComparison.OrdinalIgnoreCase)
            || nodeSpec.Kind.Equals(PipelineNodeKinds.Scorer, StringComparison.OrdinalIgnoreCase)
            || nodeSpec.Kind.Equals(PipelineNodeKinds.Judge, StringComparison.OrdinalIgnoreCase))
        {
            var upstreamHandoffsForOp = CollectUpstreamHandoffs(run, candidate.NodeId);
            var opInput = BuildOperatorInputText(run, upstreamHandoffsForOp);
            var evalRes = await _agentRunner.EvaluateOperatorNodeAsync(new PipelineOperatorEvalRequest
            {
                WorkspaceId = run.WorkspaceId,
                RunId = run.RunId,
                Node = nodeSpec,
                InputText = opInput,
                RunDefaultRouteKey = run.DefaultCheckerRouteKey ?? run.DefaultNodeRouteKey,
                GraphDefaultRouteKey = run.Definition?.DefaultCheckerRouteKey ?? run.Definition?.DefaultNodeRouteKey
            }, ct);
            var result = evalRes.FiredPort is null || evalRes.OutputJson is null ? ResolveOperator(nodeSpec, evalRes) : null;
            return await CompleteDeterministicOrBranchComponentAsync(
                run, nodeSpec, lease,
                succeeded: evalRes.Succeeded && (evalRes.FiredPort is not null || result is not null),
                firedPort: evalRes.FiredPort ?? result?.FiredPort ?? "failed",
                summaryText: evalRes.Succeeded ? evalRes.SummaryMarkdown : $"[Jev 算子失败] {evalRes.Error}",
                reasonCode: evalRes.Succeeded ? (evalRes.Passed ? $"{nodeSpec.Kind}.passed" : $"{nodeSpec.Kind}.rejected") : $"{nodeSpec.Kind}.error",
                outputJson: evalRes.OutputJson ?? result?.Output.GetRawText(),
                ct);
        }

        // 2.8 计数器组件（counter）
        if (nodeSpec.Kind.Equals(PipelineNodeKinds.Counter, StringComparison.OrdinalIgnoreCase))
        {
            var counterKey = nodeSpec.Config.TryGetValue("counterKey", out var ck) && !string.IsNullOrWhiteSpace(ck) ? ck.Trim() : nodeSpec.NodeId;
            var increment = nodeSpec.Config.TryGetValue("increment", out var incStr) && int.TryParse(incStr, out var inc) ? inc : 1;
            var maxCount = nodeSpec.Config.TryGetValue("maxCount", out var maxStr) && int.TryParse(maxStr, out var mc) ? mc : 3;
            var newVal = await IncrementRunCounterAsync(candidate, counterKey, increment, ct);
            var withinLimit = newVal <= maxCount;
            return await CompleteDeterministicOrBranchComponentAsync(
                run, nodeSpec, lease,
                succeeded: true,
                firedPort: withinLimit ? "withinLimit" : "exceeded",
                summaryText: $"**计数器 `{counterKey}`**：当前值 `{newVal}` / 上限 `{maxCount}` → **{(withinLimit ? "未超限（继续）" : "已超限（走打回/跳出分支）")}**",
                reasonCode: withinLimit ? "counter.within_limit" : "counter.exceeded",
                outputJson: JsonSerializer.Serialize(new { counterKey, count = newVal, maxCount, remaining = Math.Max(0, maxCount - newVal), withinLimit }),
                ct);
        }

        // 2.9 条件分支器组件（condition）
        if (nodeSpec.Kind.Equals(PipelineNodeKinds.Condition, StringComparison.OrdinalIgnoreCase))
        {
            var upstreamHandoffsForCond = CollectUpstreamHandoffs(run, candidate.NodeId);
            var (matched, detail) = await EvaluateConditionComponentAsync(run, nodeSpec, upstreamHandoffsForCond, ct);
            return await CompleteDeterministicOrBranchComponentAsync(
                run, nodeSpec, lease,
                succeeded: true,
                firedPort: matched ? "true" : "false",
                summaryText: $"**条件判定**：{detail} → **{(matched ? "条件成立（通过）" : "条件不成立（走打回分支）")}**",
                reasonCode: matched ? "condition.matched" : "condition.unmatched",
                outputJson: JsonSerializer.Serialize(new { matched, expression = nodeSpec.Config.GetValueOrDefault("expression"), detail }),
                ct);
        }

        // 2.10 Python / C# 编译执行组件（codeExec）
        if (nodeSpec.Kind.Equals(PipelineNodeKinds.CodeExec, StringComparison.OrdinalIgnoreCase))
        {
            var upstreamHandoffsForCode = CollectUpstreamHandoffs(run, candidate.NodeId);
            var (ok, outputMd, outputJson) = await ExecuteCodeComponentAsync(run, nodeSpec, lease, upstreamHandoffsForCode, ct);
            return await CompleteDeterministicOrBranchComponentAsync(
                run, nodeSpec, lease,
                succeeded: ok,
                firedPort: ok ? "completed" : "failed",
                summaryText: outputMd,
                reasonCode: ok ? "code_exec.exit_zero" : "code_exec.failed",
                outputJson: outputJson,
                ct);
        }

        // 2.11 WEB 请求组件（httpRequest）
        if (nodeSpec.Kind.Equals(PipelineNodeKinds.HttpRequest, StringComparison.OrdinalIgnoreCase))
        {
            var upstreamHandoffsForHttp = CollectUpstreamHandoffs(run, candidate.NodeId);
            var (ok, outputMd, outputJson) = await ExecuteHttpComponentAsync(run, nodeSpec, upstreamHandoffsForHttp, ct);
            return await CompleteDeterministicOrBranchComponentAsync(
                run, nodeSpec, lease,
                succeeded: ok,
                firedPort: ok ? "completed" : "failed",
                summaryText: outputMd,
                reasonCode: ok ? "http_request.ok" : "http_request.failed",
                outputJson: outputJson,
                ct);
        }

        // 2.12 延迟等待组件（delay）
        if (nodeSpec.Kind.Equals(PipelineNodeKinds.Delay, StringComparison.OrdinalIgnoreCase))
        {
            var delaySec = nodeSpec.Config.TryGetValue("delaySeconds", out var ds) && int.TryParse(ds, out var sec) ? Math.Clamp(sec, 1, 86400) : 5;
            if (!candidate.NextEligibleAtUtc.HasValue)
            {
                var snap = await _isolation.CaptureSnapshotAsync(lease, commitChanges: false, null, ct);
                var deferOutcome = new PipelineVerificationOutcome
                {
                    FinalDecision = PipelineVerificationDecision.Defer,
                    NextNodeStatus = PipelineNodeLifecycleStatus.Deferred,
                    ShouldContinueLoop = false,
                    DeferSeconds = delaySec,
                    ReasonCode = "delay.scheduled",
                    Summary = $"延迟等待组件已挂起，将在 {delaySec} 秒后自动恢复推进。"
                };
                await PersistVerificationAndTransitionAsync(
                    run, nodeSpec, lease, snap,
                    $"已安排延迟等待 {delaySec} 秒。",
                    loopCount: 1, noProgress: 0, evidenceFingerprint: $"delay:{delaySec}",
                    l1Results: Array.Empty<PipelineL1CheckResult>(), outcome: deferOutcome, ct);
                return true;
            }
            return await CompleteDeterministicOrBranchComponentAsync(
                run, nodeSpec, lease,
                succeeded: true,
                firedPort: "completed",
                summaryText: $"延迟等待 {delaySec} 秒已到期，放行下游节点。",
                reasonCode: "delay.completed",
                outputJson: JsonSerializer.Serialize(new { delaySeconds = delaySec }),
                ct);
        }

        // 2.13 数据模板变换组件（transform）
        if (nodeSpec.Kind.Equals(PipelineNodeKinds.Transform, StringComparison.OrdinalIgnoreCase))
        {
            var upstreamHandoffsForTx = CollectUpstreamHandoffs(run, candidate.NodeId);
            var upstreamText = BuildOperatorInputText(run, upstreamHandoffsForTx);
            var tpl = nodeSpec.Config.TryGetValue("template", out var t) && !string.IsNullOrWhiteSpace(t) ? t : "{{upstream}}";
            var rendered = PipelineTemplateRenderer.Render(tpl, ExpressionContext(run, nodeSpec.NodeId, upstreamText));
            return await CompleteDeterministicOrBranchComponentAsync(
                run, nodeSpec, lease,
                succeeded: true,
                firedPort: "completed",
                summaryText: rendered,
                reasonCode: "transform.completed",
                outputJson: JsonSerializer.Serialize(new { value = ParseJsonOrText(rendered) }),
                ct);
        }

        // 3. 拼装上游 Handoff 上下文 + 本节点任务目标 + 历史交互消息
        var upstreamHandoffs = CollectUpstreamHandoffs(run, candidate.NodeId);
        var promptSpec = nodeSpec with { Objective = PipelineTemplateRenderer.Render(nodeSpec.Objective, ExpressionContext(run, nodeSpec.NodeId, BuildOperatorInputText(run, upstreamHandoffs))) };
        var basePrompt = BuildNodeExecutionPrompt(run, promptSpec, upstreamHandoffs, lease);

        var loopCount = candidate.VerificationLoopCount;
        var noProgress = candidate.ConsecutiveNoProgressCount;
        var prevFingerprint = candidate.LastEvidenceFingerprint;
        string? loopFeedback = null;

        var maxLoops = Math.Clamp(nodeSpec.CompletionGate.MaxVerificationLoops, 1, PipelineCompletionGateEvaluator.MaxAllowedLoopsHardCap);

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var freshRun = await GetRunAsync(runId, ct);
            if (freshRun is null || freshRun.Status == TaskPipelineRunStatus.Cancelled)
                return true;

            var freshNode = freshRun.Nodes.First(n => n.NodeId == candidate.NodeId);
            if (freshNode.Attempt != candidate.Attempt || freshNode.Status != PipelineNodeLifecycleStatus.Running)
                return false;
            if (freshRun.Status == TaskPipelineRunStatus.Paused)
            {
                await using var pauseDb = await _dbFactory.CreateDbContextAsync(ct);
                var pauseConn = await OpenAsync(pauseDb, ct);
                if (await ExecAsync(pauseConn, null, """
                    UPDATE pipeline_node_runs SET status=$paused WHERE run_id=$rid AND node_id=$nid
                        AND attempt=$attempt AND status=$running
                        AND EXISTS(SELECT 1 FROM pipeline_runs WHERE run_id=$rid AND status=$pausedRun);
                    """, ct, ("$rid",runId), ("$nid",candidate.NodeId), ("$attempt",candidate.Attempt),
                    ("$running",(int)PipelineNodeLifecycleStatus.Running), ("$paused",(int)PipelineNodeLifecycleStatus.Paused),
                    ("$pausedRun",(int)TaskPipelineRunStatus.Paused)) == 1) return true;
                continue;
            }
            loopCount++;

            var turnPrompt = string.IsNullOrWhiteSpace(loopFeedback)
                ? basePrompt
                : $"【完成门禁反馈 · 第 {loopCount} 轮】\n{loopFeedback}\n\n请基于以上反馈继续完成本节点目标。";

            PipelineNodeAgentTurnResult turnResult;
            if (string.Equals(nodeSpec.Kind, "tool", StringComparison.OrdinalIgnoreCase))
            {
                turnResult = await ExecuteBuiltinToolNodeAsync(freshRun, freshNode, nodeSpec, lease, upstreamHandoffs, ct);
            }
            else
            {
                // While the command is queued or executing, only its started, leased run is evidence.
                _executing[(runId, candidate.NodeId, candidate.Attempt)] = false;
                turnResult = await _agentRunner.RunNodeTurnAsync(new PipelineNodeAgentTurnRequest
                {
                    Causation = EventCausationContext.Current,
                    Attempt = freshNode.Attempt,
                    TaskId = run.TaskId,
                    ActorId = run.CreatedBy,
                    WorkspaceId = run.WorkspaceId,
                    RunId = run.RunId,
                    RootSessionId = run.RootSessionId,
                    SubSessionId = freshNode.SubSessionId ?? $"pipe-{run.RunId}-{nodeSpec.NodeId}",
                    Node = nodeSpec,
                    WorkingDirectoryPath = lease.WorkingDirectoryPath,
                    Prompt = turnPrompt,
                    ConversationHistory = freshNode.Messages,
                    LoopIndex = loopCount,
                    RunDefaultRouteKey = run.DefaultNodeRouteKey,
                    GraphDefaultRouteKey = run.Definition?.DefaultNodeRouteKey
                }, ct);
                _executing[(runId, candidate.NodeId, candidate.Attempt)] = true;
            }

            // 落盘子代理输出消息（失败时同时保留真实失败原因与子代理原始阻塞/诊断报告，不丢弃详情）
            var errorDetail = string.IsNullOrWhiteSpace(turnResult.Error) ? "未知错误" : turnResult.Error.Trim();
            var rawReply = turnResult.Reply?.Trim() ?? string.Empty;
            var replyText = turnResult.Succeeded
                ? rawReply
                : (!string.IsNullOrWhiteSpace(rawReply) && !string.Equals(rawReply, errorDetail, StringComparison.Ordinal)
                    ? $"[节点执行受阻] {errorDetail}\n\n{rawReply}"
                    : $"[节点执行错误] {errorDetail}");
            await RecordNodeTurnMessageAsync(runId, nodeSpec.NodeId, replyText, turnResult.Reasoning, turnResult.ToolCallsJson, ct);

            // 采集隔离目录快照
            var snapshot = await _isolation.CaptureSnapshotAsync(
                lease,
                commitChanges: string.Equals(nodeSpec.PermissionMode, "explicitWrite", StringComparison.OrdinalIgnoreCase),
                commitMessage: $"chore(pipeline): {nodeSpec.NodeId} loop {loopCount}",
                ct);
            lease = lease with { HeadCommitSha = snapshot.HeadCommitSha ?? lease.HeadCommitSha };

            // 运行 L1 确定性程序检查器
            var l1Results = await RunL1ChecksAsync(run, nodeSpec, lease, snapshot, ct, rawReply);

            // 运行 L2 语义检查器子代理 / 分类器
            // 若阶段子代理自身执行异常失败，直接透传明确的执行错误，不再徒耗 Checker 调用并产生误导性 checker_verdict_invalid。
            PipelineL2CheckerVerdict? l2Verdict = null;
            if (!turnResult.Succeeded)
            {
                var briefError = Truncate(errorDetail, 300);
                l2Verdict = new PipelineL2CheckerVerdict
                {
                    Decision = PipelineVerificationDecision.NeedHuman,
                    Confidence = 1.0,
                    ReasonCode = "agent_execution_failed",
                    Summary = $"阶段子代理执行受阻：{Truncate(errorDetail, 400)}",
                    QuestionForHuman = $"阶段子代理执行受阻：{briefError}。请查看对话详情并补充输入/指令后恢复重试，或一键交由主代理接管。",
                    ParseSucceeded = true
                };
            }
            else if (nodeSpec.CompletionGate.L2Checker.Enabled)
            {
                l2Verdict = await _agentRunner.EvaluateNodeTurnAsync(new PipelineCheckerRequest
                {
                    WorkspaceId = run.WorkspaceId,
                    RunId = run.RunId,
                    Node = nodeSpec,
                    SubAgentReply = replyText,
                    L1Results = l1Results,
                    IsolationSnapshot = snapshot,
                    LoopIndex = loopCount,
                    MaxLoops = maxLoops,
                    RunDefaultCheckerRouteKey = run.DefaultCheckerRouteKey ?? run.DefaultNodeRouteKey,
                    GraphDefaultCheckerRouteKey = run.Definition?.DefaultCheckerRouteKey ?? run.Definition?.DefaultNodeRouteKey
                }, ct);
            }

            // 调用纯策略组件裁决下一步状态
            var evidenceFingerprint = ComputeEvidenceFingerprint(snapshot.EvidenceFingerprint, l1Results, replyText);
            var outcome = PipelineCompletionGateEvaluator.Evaluate(new PipelineVerificationInput
            {
                LoopIndex = loopCount,
                ConsecutiveNoProgressCount = noProgress,
                PreviousEvidenceFingerprint = prevFingerprint,
                CurrentEvidenceFingerprint = evidenceFingerprint,
                BudgetExhausted = turnResult.BudgetExhausted,
                EmptySubAgentReply = string.IsNullOrWhiteSpace(turnResult.Reply),
                ExpectedL1Checks = nodeSpec.CompletionGate.L1Checks,
                L1Results = l1Results,
                L2Verdict = l2Verdict,
                Policy = new PipelineCompletionGatePolicy
                {
                    MaxVerificationLoops = nodeSpec.CompletionGate.MaxVerificationLoops,
                    NoProgressThreshold = nodeSpec.CompletionGate.NoProgressThreshold,
                    RequireL1Pass = nodeSpec.CompletionGate.RequireL1Pass,
                    RequireL2Checker = nodeSpec.CompletionGate.L2Checker.Enabled,
                    ApprovalGateMode = effectiveGate,
                    ExhaustionBehavior = nodeSpec.CompletionGate.ExhaustionBehavior
                }
            });

            noProgress = outcome.NextConsecutiveNoProgressCount;
            prevFingerprint = evidenceFingerprint;

            var settlement = await PersistVerificationAndTransitionAsync(
                run,
                nodeSpec,
                lease,
                snapshot,
                replyText,
                loopCount,
                noProgress,
                evidenceFingerprint,
                l1Results,
                outcome,
                ct, turn: turnResult);
            if (settlement is null) return false;
            outcome = settlement;

            if (!outcome.ShouldContinueLoop)
            {
                var lifecycle = outcome.NextNodeStatus switch
                {
                    PipelineNodeLifecycleStatus.Completed => "onCompleted",
                    PipelineNodeLifecycleStatus.Failed => "onFailed",
                    PipelineNodeLifecycleStatus.AwaitingHumanInput => "onNeedHuman",
                    _ => null
                };
                if (lifecycle is not null)
                    await ExecuteNodeHooksAsync(run, nodeSpec, lifecycle, "system", ct);
                return true;
            }

            loopFeedback = outcome.FeedbackToSubAgent ?? outcome.Summary;
        }
    }

    // ─── Triggers & Multi-Source Event Routing (Phase 3) ──────────────────

    public async Task<IReadOnlyList<TaskPipelineTriggerRecord>> ListTriggersAsync(
        string workspaceId,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        return await ReadTriggersAsync(conn, null, workspaceId, ct);
    }

    private static async Task<IReadOnlyList<TaskPipelineTriggerRecord>> ReadTriggersAsync(
        DbConnection conn, DbTransaction? tx, string workspaceId, CancellationToken ct)
    {
        var list = new List<TaskPipelineTriggerRecord>();

        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT workspace_id, trigger_id, graph_id, source_kind, source_adapter,
                   event_type, filter_json, enabled, updated_at
            FROM pipeline_triggers
            WHERE workspace_id = $ws
            ORDER BY updated_at DESC;
            """;
        AddParam(cmd, "$ws", workspaceId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var filter = JsonSerializer.Deserialize<Dictionary<string, string>>(reader.GetString(6), PipelineDslJson.Options)
                ?? new Dictionary<string, string>(StringComparer.Ordinal);
            list.Add(new TaskPipelineTriggerRecord
            {
                WorkspaceId = reader.GetString(0),
                TriggerId = reader.GetString(1),
                GraphId = reader.GetString(2),
                SourceKind = (PipelineTriggerSourceKind)reader.GetInt32(3),
                SourceAdapter = reader.GetString(4),
                EventType = reader.GetString(5),
                Filter = filter,
                Enabled = reader.GetInt32(7) != 0,
                UpdatedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(8))
            });
        }
        return list;
    }

    public async Task<TaskPipelineTriggerRecord> UpsertTriggerAsync(
        TaskPipelineTriggerRecord trigger,
        CancellationToken ct = default)
    {
        var updated = trigger with { UpdatedAtUtc = DateTimeOffset.UtcNow };
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await UpsertTriggerInternalAsync(conn, tx, updated, ct);
        await tx.CommitAsync(ct);
        return updated;
    }

    public async Task<bool> DeleteTriggerAsync(string workspaceId, string triggerId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var deleted = await ExecAsync(conn, tx,
            "DELETE FROM pipeline_triggers WHERE workspace_id = $ws AND trigger_id = $tid;",
            ct, ("$ws", workspaceId), ("$tid", triggerId));
        await tx.CommitAsync(ct);
        return deleted > 0;
    }

    public async Task<IReadOnlyList<TaskPipelineTriggerDeliveryRecord>> ListTriggerDeliveriesAsync(
        string workspaceId,
        int limit = 50,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        var list = new List<TaskPipelineTriggerDeliveryRecord>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT workspace_id, idempotency_key, event_id, triggered_runs_json, occurred_at,
                   event_type, source_kind, source_adapter, payload_json
            FROM pipeline_trigger_deliveries
            WHERE workspace_id = $ws
            ORDER BY occurred_at DESC
            LIMIT $lim;
            """;
        AddParam(cmd, "$ws", workspaceId);
        AddParam(cmd, "$lim", Math.Clamp(limit, 1, 200));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new TaskPipelineTriggerDeliveryRecord
            {
                WorkspaceId = r.GetString(0),
                IdempotencyKey = r.GetString(1),
                EventId = r.GetString(2),
                TriggeredRunIds = JsonSerializer.Deserialize<string[]>(r.GetString(3)) ?? Array.Empty<string>(),
                OccurredAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(4)),
                EventType = r.IsDBNull(5) ? string.Empty : r.GetString(5),
                SourceKind = (PipelineTriggerSourceKind)(r.IsDBNull(6) ? 0 : r.GetInt32(6)),
                SourceAdapter = r.IsDBNull(7) ? string.Empty : r.GetString(7),
                PayloadJson = r.IsDBNull(8) ? null : r.GetString(8)
            });
        }
        return list;
    }

    // ─── Custom Events & Custom Hooks Registry ────────────────────────────

    public async Task<IReadOnlyList<TaskPipelineCustomEventRecord>> ListCustomEventsAsync(
        string workspaceId,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        var list = new List<TaskPipelineCustomEventRecord>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT workspace_id, event_type, display_name, description, sample_payload_json, updated_at
            FROM pipeline_custom_events
            WHERE workspace_id = $ws
            ORDER BY updated_at DESC;
            """;
        AddParam(cmd, "$ws", workspaceId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new TaskPipelineCustomEventRecord
            {
                WorkspaceId = r.GetString(0),
                EventType = r.GetString(1),
                DisplayName = r.GetString(2),
                Description = r.GetString(3),
                SamplePayloadJson = r.GetString(4),
                UpdatedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(5))
            });
        }
        return list;
    }

    public async Task<TaskPipelineCustomEventRecord> UpsertCustomEventAsync(
        TaskPipelineCustomEventRecord customEvent,
        CancellationToken ct = default)
    {
        var updated = customEvent with { UpdatedAtUtc = DateTimeOffset.UtcNow };
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await ExecAsync(conn, tx, """
            INSERT INTO pipeline_custom_events (
                workspace_id, event_type, display_name, description, sample_payload_json, updated_at)
            VALUES ($ws, $et, $dn, $desc, $sample, $uat)
            ON CONFLICT(workspace_id, event_type) DO UPDATE SET
                display_name = excluded.display_name,
                description = excluded.description,
                sample_payload_json = excluded.sample_payload_json,
                updated_at = excluded.updated_at;
            """, ct,
            ("$ws", updated.WorkspaceId),
            ("$et", updated.EventType.Trim()),
            ("$dn", updated.DisplayName.Trim()),
            ("$desc", updated.Description ?? string.Empty),
            ("$sample", string.IsNullOrWhiteSpace(updated.SamplePayloadJson) ? "{}" : updated.SamplePayloadJson),
            ("$uat", updated.UpdatedAtUtc.ToUnixTimeMilliseconds()));
        await tx.CommitAsync(ct);
        return updated;
    }

    public async Task<bool> DeleteCustomEventAsync(string workspaceId, string eventType, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var deleted = await ExecAsync(conn, tx,
            "DELETE FROM pipeline_custom_events WHERE workspace_id = $ws AND event_type = $et;",
            ct, ("$ws", workspaceId), ("$et", eventType));
        await tx.CommitAsync(ct);
        return deleted > 0;
    }

    public async Task<IReadOnlyList<TaskPipelineCustomHookRecord>> ListCustomHooksAsync(
        string workspaceId,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        var list = new List<TaskPipelineCustomHookRecord>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT workspace_id, hook_id, name, lifecycle_event, action, target_event_type,
                   payload_template, description, enabled, updated_at
            FROM pipeline_custom_hooks
            WHERE workspace_id = $ws
            ORDER BY updated_at DESC;
            """;
        AddParam(cmd, "$ws", workspaceId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new TaskPipelineCustomHookRecord
            {
                WorkspaceId = r.GetString(0),
                HookId = r.GetString(1),
                Name = r.GetString(2),
                LifecycleEvent = r.GetString(3),
                Action = r.GetString(4),
                TargetEventType = r.IsDBNull(5) ? null : r.GetString(5),
                PayloadTemplate = r.IsDBNull(6) ? null : r.GetString(6),
                Description = r.GetString(7),
                Enabled = r.GetInt32(8) != 0,
                UpdatedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(9))
            });
        }
        return list;
    }

    public async Task<TaskPipelineCustomHookRecord> UpsertCustomHookAsync(
        TaskPipelineCustomHookRecord customHook,
        CancellationToken ct = default)
    {
        var updated = customHook with { UpdatedAtUtc = DateTimeOffset.UtcNow };
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await ExecAsync(conn, tx, """
            INSERT INTO pipeline_custom_hooks (
                workspace_id, hook_id, name, lifecycle_event, action, target_event_type,
                payload_template, description, enabled, updated_at)
            VALUES ($ws, $hid, $name, $le, $act, $tet, $pt, $desc, $en, $uat)
            ON CONFLICT(workspace_id, hook_id) DO UPDATE SET
                name = excluded.name,
                lifecycle_event = excluded.lifecycle_event,
                action = excluded.action,
                target_event_type = excluded.target_event_type,
                payload_template = excluded.payload_template,
                description = excluded.description,
                enabled = excluded.enabled,
                updated_at = excluded.updated_at;
            """, ct,
            ("$ws", updated.WorkspaceId),
            ("$hid", updated.HookId.Trim()),
            ("$name", updated.Name.Trim()),
            ("$le", updated.LifecycleEvent),
            ("$act", updated.Action),
            ("$tet", updated.TargetEventType),
            ("$pt", updated.PayloadTemplate),
            ("$desc", updated.Description ?? string.Empty),
            ("$en", updated.Enabled ? 1 : 0),
            ("$uat", updated.UpdatedAtUtc.ToUnixTimeMilliseconds()));
        await tx.CommitAsync(ct);
        return updated;
    }

    public async Task<bool> DeleteCustomHookAsync(string workspaceId, string hookId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var deleted = await ExecAsync(conn, tx,
            "DELETE FROM pipeline_custom_hooks WHERE workspace_id = $ws AND hook_id = $hid;",
            ct, ("$ws", workspaceId), ("$hid", hookId));
        await tx.CommitAsync(ct);
        return deleted > 0;
    }

    public Task<PipelineTriggerDispatchResult> DispatchTriggerEventAsync(
        PipelineTriggerEventEnvelope envelope, CancellationToken ct = default)
        => DispatchStartAsync(null, envelope, ct);

    private async Task<PipelineTriggerDispatchResult> DispatchStartAsync(TaskPipelineRunRecord? parent,
        PipelineTriggerEventEnvelope envelope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        if (PuddingCode.Abstractions.WorkflowEvents.IsReceipt(envelope.EventType)
            || envelope.SourceAdapter == "projection" || envelope.ActorKind == "projection"
            || parent?.TriggerEventId != null
            || parent == null && (envelope.SourceAdapter is "workflow_event_emit" or "component_hook"
                || envelope.ActorKind is "workflow" or "hook"))
            return new() { EventId = envelope.EventId };

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);

        // 先识别重投，再检查依赖。所有匹配的运行和投递记录一起提交，受阻时可原样重试。
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var tx = transaction.GetDbTransaction();
        await using (var dup = conn.CreateCommand())
        {
            dup.Transaction = tx;
            dup.CommandText = "SELECT event_id, triggered_runs_json FROM pipeline_trigger_deliveries WHERE workspace_id = $ws AND idempotency_key = $ik;";
            AddParam(dup, "$ws", envelope.WorkspaceId);
            AddParam(dup, "$ik", envelope.IdempotencyKey);
            await using var reader = await dup.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                var prevRuns = JsonSerializer.Deserialize<string[]>(reader.GetString(1)) ?? Array.Empty<string>();
                return new PipelineTriggerDispatchResult
                {
                    EventId = reader.GetString(0),
                    Deduplicated = true,
                    TriggeredRunIds = prevRuns
                };
            }
        }

        var current = EventCausationContext.Current;
        var depth = Math.Max(envelope.TriggerDepth, (parent?.TriggerDepth ?? current?.TriggerDepth ?? -1) + 1);
        var chain = parent?.CorrelationId ?? parent?.RunId ?? current?.CorrelationId ?? envelope.CorrelationId ?? envelope.EventId;
        using var cause = EventCausationContext.Push(chain, envelope.EventId, depth, parent?.GraphId);
        var triggers = await ReadTriggersAsync(conn, tx, envelope.WorkspaceId, ct);
        var matched = triggers.Where(t =>
            t.Enabled
            && t.GraphId != parent?.GraphId
            && t.SourceKind == envelope.SourceKind
            && (t.SourceAdapter == envelope.SourceAdapter ||
                t.SourceKind == PipelineTriggerSourceKind.InternalDomain && t.SourceAdapter == "event_hub")
            && string.Equals(t.EventType, envelope.EventType, StringComparison.OrdinalIgnoreCase)
            && MatchesFilter(t.Filter, envelope.Attributes)).ToArray();

        if (depth >= _maxTriggerDepth)
        {
            _logger.LogWarning("Trigger {EventId} stopped at depth {Depth} in chain {Chain}", envelope.EventId, depth, chain);
            matched = [];
        }
        else if (matched.Length > 0)
        {
            // Same SQLite writer lock as InsertRunAsync. A sibling or an indirect parent also counts.
            var previous = await db.Database.SqlQuery<string>($"""
                SELECT graph_id AS Value FROM pipeline_runs
                WHERE workspace_id={envelope.WorkspaceId} AND correlation_id={chain}
                """).ToListAsync(ct);
            var seen = previous.ToHashSet(StringComparer.Ordinal);
            var allowed = matched.Where(t => seen.Add(t.GraphId)).ToArray();
            if (allowed.Length != matched.Length)
                _logger.LogWarning("Trigger {EventId} blocked reentry in chain {Chain}", envelope.EventId, chain);
            matched = allowed;
        }

        var runIds = new List<string>();
        var slots = new List<Slot>();
        using var match = matched.Length > 0 ? TriggerActivities.StartActivity("trigger.matched") : null;
        match?.SetTag("event.kind", envelope.EventType);
        match?.SetTag("event.id", envelope.EventId);
        WorkspaceTaskEntity? task = null;
        if (matched.Length > 0)
        {
            if (envelope.TaskId is { } id)
            {
                task = await TaskStartCommand.RequireAvailableAsync(db, envelope.WorkspaceId, id, null, ct);
                if (Policy(_gates?.CurrentValue, envelope.WorkspaceId, id) != null)
                    throw new PipelineTriggerRejectedException("单卡模板不可由自定义触发器替换。");
            }
            await CheckTaskDependenciesAsync(db, envelope.WorkspaceId, envelope.TaskId, ct);
        }
        foreach (var trigger in matched)
        {
            var def = await ReadDefinitionAsync(conn, tx, envelope.WorkspaceId, trigger.GraphId, ct);
            if (def is null)
            {
                _logger.LogWarning("[TaskPipeline] Missing graph {GraphId} for event {EventId}", trigger.GraphId, envelope.EventId);
                continue;
            }
            if (trigger.GraphId == SingleGraph) throw new PipelineTriggerRejectedException("单卡模板不接受自定义触发器。");
            var request = new StartPipelineRunRequest
            {
                WorkspaceId = envelope.WorkspaceId,
                GraphId = trigger.GraphId,
                TaskId = envelope.TaskId,
                InputPayloadJson = envelope.PayloadJson,
                InitialPrompt = $"[触发事件 {envelope.EventType} / {envelope.SourceAdapter}]\n{envelope.PayloadJson ?? "(无附加载荷)"}",
                Actor = $"{envelope.ActorKind}:{envelope.ActorId}",
                TriggerEventId = envelope.EventId
            };
            if (IsTaskCreated(envelope.SourceKind, envelope.SourceAdapter, envelope.EventType)
                && def.Document.Nodes.Any(IsIssueIntake))
            {
                // 已保存的模板可能没有字段映射。只补本次运行的快照，不重存工作区定义或改变触发开关。
                var mapped = WithIssueInputMappings(def.Document);
                if (mapped != def.Document)
                    def = def with { Document = mapped, DefinitionJson = PipelineDslJson.Serialize(mapped) };
                request = request with
                {
                    Title = task?.Title,
                    InputPayloadJson = MapIssueInput(envelope.PayloadJson, task),
                    InitialPrompt = "请按任务正文和验收标准处理此问题。"
                };
            }
            runIds.Add(await InsertRunAsync(conn, tx, def, request, ct));
            slots.Add(new(trigger.TriggerId, true, runIds[^1], def.RevisionId));
        }
        if (slots.Count > 0 && envelope.TaskId != null)
            await BindAsync(db, envelope.WorkspaceId, envelope.TaskId, slots, null, ct);

        await using (var record = conn.CreateCommand())
        {
            record.Transaction = tx;
            record.CommandText = """
                INSERT INTO pipeline_trigger_deliveries (
                    workspace_id, idempotency_key, event_id, triggered_runs_json, occurred_at,
                    event_type, source_kind, source_adapter, payload_json)
                VALUES ($ws, $ik, $eid, $runs, $at, $et, $sk, $sa, $pj);
                """;
            AddParam(record, "$ws", envelope.WorkspaceId);
            AddParam(record, "$ik", envelope.IdempotencyKey);
            AddParam(record, "$eid", envelope.EventId);
            AddParam(record, "$runs", JsonSerializer.Serialize(runIds));
            AddParam(record, "$at", envelope.OccurredAtUtc.ToUnixTimeMilliseconds());
            AddParam(record, "$et", envelope.EventType);
            AddParam(record, "$sk", (int)envelope.SourceKind);
            AddParam(record, "$sa", envelope.SourceAdapter);
            AddParam(record, "$pj", envelope.PayloadJson);
            await record.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);

        return new PipelineTriggerDispatchResult
        {
            EventId = envelope.EventId,
            Deduplicated = false,
            TriggeredRunIds = runIds
        };
    }

    // ─── Internal Helpers ─────────────────────────────────────────────────

    private async Task<WorkspaceIsolationLease> EnsureNodeLeaseAsync(
        TaskPipelineRunRecord run,
        TaskPipelineNodeRunRecord nodeRun,
        PipelineNodeSpec nodeSpec,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(nodeRun.LeaseId)
            && !string.IsNullOrWhiteSpace(nodeRun.WorkingDirectoryPath)
            && Directory.Exists(nodeRun.WorkingDirectoryPath))
        {
            return new WorkspaceIsolationLease
            {
                LeaseId = nodeRun.LeaseId,
                RunId = run.RunId,
                NodeId = nodeRun.NodeId,
                Attempt = nodeRun.Attempt,
                EffectiveMode = nodeRun.EffectiveIsolationMode ?? WorkspaceIsolationMode.DirectoryWeakIsolation,
                WorkingDirectoryPath = nodeRun.WorkingDirectoryPath,
                GitRepositoryRoot = nodeRun.GitRepositoryRoot,
                SharedFromLeaseId = nodeRun.SharedFromLeaseId,
                GitBranchName = nodeRun.GitBranchName,
                BaseCommitSha = nodeRun.BaseCommitSha,
                HeadCommitSha = nodeRun.HeadCommitSha
            };
        }

        var def = run.Definition!;
        var policy = nodeSpec.Isolation ?? def.DefaultIsolation;
        var selectedSources = CollectUpstreamHandoffs(run, nodeSpec.NodeId).Select(h => h.FromNodeId).ToHashSet();
        var upstreamEdges = def.Edges.Where(e => e.ToNodeId == nodeSpec.NodeId && selectedSources.Contains(e.FromNodeId)).ToArray();
        WorkspaceIsolationLease? upstreamLease = null;
        int upstreamConsumerCount = 1;

        if (upstreamEdges.Length > 0)
        {
            var upstreamNodeId = upstreamEdges[0].FromNodeId;
            upstreamConsumerCount = def.Edges.Count(e => e.FromNodeId == upstreamNodeId);
            var upRun = run.Nodes.FirstOrDefault(n => n.NodeId == upstreamNodeId);
            if (upRun is not null && !string.IsNullOrWhiteSpace(upRun.LeaseId) && !string.IsNullOrWhiteSpace(upRun.WorkingDirectoryPath))
            {
                upstreamLease = new WorkspaceIsolationLease
                {
                    LeaseId = upRun.LeaseId,
                    RunId = run.RunId,
                    NodeId = upRun.NodeId,
                    Attempt = upRun.Attempt,
                    EffectiveMode = upRun.EffectiveIsolationMode ?? WorkspaceIsolationMode.DirectoryWeakIsolation,
                    WorkingDirectoryPath = upRun.WorkingDirectoryPath,
                    GitBranchName = upRun.GitBranchName,
                    BaseCommitSha = upRun.BaseCommitSha,
                    HeadCommitSha = upRun.HeadCommitSha
                };
            }
        }

        // Managed lease storage must never follow a project or explicit repository override.
        var dataWorkspaceRoot = _dataPaths?.WorkspaceRoot(run.WorkspaceId)
            ?? _workspaceRootResolver?.Invoke(run.WorkspaceId)
            ?? Path.Combine(Path.GetTempPath(), "pudding-workspaces", run.WorkspaceId);
        var storageRoot = Path.Combine(dataWorkspaceRoot, ".pudding-pipelines");
        var repository = TryResolveExplicitRepositoryRoot(run, def);
        if (run.GraphId == SingleGraph && repository == null) throw new GateIssue("workflow_repository_missing");
        var effectiveRepoRoot = repository ?? _projectRoots?.ResolveProjectRoot(run.WorkspaceId) ?? dataWorkspaceRoot;

        return await _isolation.AcquireAsync(new WorkspaceIsolationAcquireRequest
        {
            WorkspaceRoot = effectiveRepoRoot,
            PipelineStorageRoot = storageRoot,
            RunId = run.RunId,
            NodeId = nodeSpec.NodeId,
            Attempt = nodeRun.Attempt,
            Policy = policy,
            UpstreamLease = upstreamLease,
            UpstreamConsumerCount = upstreamConsumerCount
        }, ct);
    }

    private async Task TryReleaseNodeLeaseAsync(TaskPipelineNodeRunRecord node, bool removeBranch, CancellationToken ct, bool requireRelease = false)
    {
        if (string.IsNullOrWhiteSpace(node.LeaseId) || string.IsNullOrWhiteSpace(node.WorkingDirectoryPath))
            return;

        try
        {
            await _isolation.ReleaseAsync(new WorkspaceIsolationLease
            {
                LeaseId = node.LeaseId,
                RunId = node.RunId,
                NodeId = node.NodeId,
                Attempt = node.Attempt,
                EffectiveMode = node.EffectiveIsolationMode ?? WorkspaceIsolationMode.DirectoryWeakIsolation,
                WorkingDirectoryPath = node.WorkingDirectoryPath,
                GitRepositoryRoot = node.GitRepositoryRoot,
                SharedFromLeaseId = node.SharedFromLeaseId,
                GitBranchName = node.GitBranchName,
                BaseCommitSha = node.BaseCommitSha,
                HeadCommitSha = node.HeadCommitSha
            }, removeBranch, ct);
            if (requireRelease && string.IsNullOrEmpty(node.SharedFromLeaseId) && Directory.Exists(node.WorkingDirectoryPath))
                throw new IOException("隔离目录仍被占用。");
        }
        catch (Exception ex)
        {
            if (requireRelease) throw new InvalidOperationException("工作树释放失败，请重试停止执行。", ex);
            _logger.LogDebug(ex, "[TaskPipeline] Failed to release lease {LeaseId}", node.LeaseId);
        }
    }

    private async Task<PipelineNodeAgentTurnResult> ExecuteBuiltinToolNodeAsync(
        TaskPipelineRunRecord run,
        TaskPipelineNodeRunRecord nodeRun,
        PipelineNodeSpec nodeSpec,
        WorkspaceIsolationLease lease,
        IReadOnlyList<TaskPipelineHandoffRecord> upstreamHandoffs,
        CancellationToken ct)
    {
        if (string.Equals(nodeSpec.ComponentType, "builtin.task.intake", StringComparison.OrdinalIgnoreCase))
        {
            var (payload, summaryText) = BuildIntakeDocument(run, nodeRun);
            var intakePath = Path.Combine(lease.WorkingDirectoryPath, "intake.json");
            await File.WriteAllTextAsync(intakePath, payload, Encoding.UTF8, ct);
            return new PipelineNodeAgentTurnResult
            {
                Succeeded = true,
                Reply = summaryText
            };
        }

        if (string.Equals(nodeSpec.ComponentType, "builtin.git.commit", StringComparison.OrdinalIgnoreCase))
        {
            var snap = await _isolation.CaptureSnapshotAsync(lease, commitChanges: true,
                commitMessage: $"feat(pipeline): finalize run {run.RunId}", ct);
            return new PipelineNodeAgentTurnResult
            {
                Succeeded = true,
                Reply = $"提交节点完成：分支 `{snap.GitBranchName ?? "dir"}`，提交 `{snap.HeadCommitSha ?? "n/a"}`，变更文件 {snap.ChangedFiles.Count} 个。"
            };
        }

        return new PipelineNodeAgentTurnResult
        {
            Succeeded = true,
            Reply = $"工具节点 `{nodeSpec.ComponentType}` 已完成执行（上游交接 {upstreamHandoffs.Count} 份）。"
        };
    }

    private async Task<bool> UpdateNodeRunningStateAsync(TaskPipelineRunRecord run, TaskPipelineNodeRunRecord candidate, WorkspaceIsolationLease lease, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var tx = transaction.GetDbTransaction();
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var runId = run.RunId;
        var nodeId = candidate.NodeId;
        var changed = await ExecAsync(conn, tx, """
            UPDATE pipeline_node_runs
            SET status = $st,
                lease_id = $lid,
                effective_isolation_mode = $mode,
                working_directory_path = $dir,
                git_repository_root = $groot,
                git_branch_name = $branch,
                base_commit_sha = $baseSha,
                head_commit_sha = $headSha,
                shared_from_lease_id = $shared,
                updated_at = $uat
            WHERE run_id = $rid AND node_id = $nid AND attempt = $attempt AND status = $expected;
            """, ct,
            ("$st", (int)PipelineNodeLifecycleStatus.Running), ("$attempt", candidate.Attempt), ("$expected", (int)PipelineNodeLifecycleStatus.Claimed),
            ("$lid", lease.LeaseId),
            ("$mode", (int)lease.EffectiveMode),
            ("$dir", lease.WorkingDirectoryPath),
            ("$groot", lease.GitRepositoryRoot),
            ("$branch", lease.GitBranchName),
            ("$baseSha", lease.BaseCommitSha),
            ("$headSha", lease.HeadCommitSha),
            ("$shared", lease.SharedFromLeaseId),
            ("$uat", nowMs),
            ("$rid", runId),
            ("$nid", nodeId));

        if (changed == 0) return false;
        await ExecAsync(conn, tx, """
            INSERT OR IGNORE INTO pipeline_node_attempts(run_id,node_id,attempt,started_at)
            VALUES($rid,$nid,$attempt,$now)
            """, ct, ("$rid", runId), ("$nid", nodeId), ("$attempt", candidate.Attempt), ("$now", nowMs));
        if (run.GraphId == SingleGraph && run.RevisionId == RelayRevision)
        {
            await RegisterRelayAsync(db, run, candidate, lease, ct);
            await AppendEventInternalAsync(conn, tx, runId, "pipeline.node.queued", nodeId, "system",
                $"节点「{nodeId}」已登记，等待执行", nowMs, ct);
        }
        else
            await AppendEventInternalAsync(conn, tx, runId, TaskPipelineEventTypes.NodeStarted, nodeId, "system",
                $"节点「{nodeId}」开始执行（隔离模式：{lease.EffectiveMode}）", nowMs, ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    private async Task RecordNodeTurnMessageAsync(
        string runId,
        string nodeId,
        string content,
        string? reasoning,
        string? toolCallsJson,
        CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await AppendMessageInternalAsync(conn, tx, runId, nodeId, "assistant", $"subagent:{nodeId}",
            content, reasoning, toolCallsJson, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ct);
        await tx.CommitAsync(ct);
    }

    private async Task<PipelineVerificationOutcome?> PersistVerificationAndTransitionAsync(
        TaskPipelineRunRecord run,
        PipelineNodeSpec nodeSpec,
        WorkspaceIsolationLease lease,
        WorkspaceIsolationSnapshot snapshot,
        string replyText,
        int loopCount,
        int noProgress,
        string evidenceFingerprint,
        IReadOnlyList<PipelineL1CheckResult> l1Results,
        PipelineVerificationOutcome outcome,
        CancellationToken ct, string? firedPort = null, string? outputJson = null, PipelineNodeAgentTurnResult? turn = null)
    {
        // 非代理组件不经过验证循环。在事务外执行其声明的检查，交接前统一复核，禁止 needHuman 路由绕过 L1。
        var gate = nodeSpec.CompletionGate;
        if (turn is null && outcome.FinalDecision == PipelineVerificationDecision.Handoff && gate.L1Checks.Count > 0)
            l1Results = await RunL1ChecksAsync(run, nodeSpec, lease, snapshot, ct, outputJson ?? replyText);
        var l1Failure = PipelineL1Gate.Failure(gate.RequireL1Pass, gate.L1Checks, l1Results);
        if (outcome.FinalDecision == PipelineVerificationDecision.Handoff && l1Failure is not null)
        {
            firedPort = "failed";
            outcome = outcome with
            {
                FinalDecision = PipelineVerificationDecision.Abort, NextNodeStatus = PipelineNodeLifecycleStatus.Failed,
                ReasonCode = "l1_required_checks_failed", Summary = l1Failure, WasDowngraded = true
            };
        }
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var nextEligibleMs = outcome.DeferSeconds.HasValue
            ? DateTimeOffset.UtcNow.AddSeconds(outcome.DeferSeconds.Value).ToUnixTimeMilliseconds()
            : (long?)null;

        var attempt = run.Nodes.First(n => n.NodeId == nodeSpec.NodeId).Attempt;
        // A rollback, cancellation, or prior settlement can invalidate this callback.
        if (await ExecAsync(conn, tx, """
            UPDATE pipeline_node_runs SET updated_at=$now WHERE run_id=$rid AND node_id=$nid
                AND attempt=$attempt AND status=$running;
            """, ct, ("$now", nowMs), ("$rid", run.RunId), ("$nid", nodeSpec.NodeId),
            ("$attempt", attempt), ("$running", (int)PipelineNodeLifecycleStatus.Running)) == 0) return null;
        firedPort ??= outcome.NextNodeStatus switch
        {
            PipelineNodeLifecycleStatus.Completed or PipelineNodeLifecycleStatus.AwaitingHandoffApproval => "completed",
            PipelineNodeLifecycleStatus.Failed => "failed",
            PipelineNodeLifecycleStatus.AwaitingHumanInput => "needHuman",
            _ => null
        };
        if (l1Failure is null && outcome.NextNodeStatus == PipelineNodeLifecycleStatus.AwaitingHumanInput && run.Definition!.Edges.Any(
            e => e.FromNodeId == nodeSpec.NodeId && string.Equals(e.EffectiveSourcePort,"needHuman",StringComparison.OrdinalIgnoreCase)))
            outcome = outcome with { NextNodeStatus = PipelineNodeLifecycleStatus.Completed, FinalDecision = PipelineVerificationDecision.Handoff };
        outputJson ??= DefaultOutput(nodeSpec, run, snapshot, replyText, outcome, turn);
        if (outcome.FinalDecision == PipelineVerificationDecision.Handoff && ValidateOutput(nodeSpec, outputJson) is { } problem)
        {
            firedPort = "failed";
            outcome = outcome with
            {
                NextNodeStatus = PipelineNodeLifecycleStatus.Failed, FinalDecision = PipelineVerificationDecision.Abort,
                ReasonCode = "output.schema_invalid", Summary = problem, ShouldContinueLoop = false
            };
        }
        await ExecAsync(conn, tx, """
            UPDATE pipeline_node_attempts SET fired_port=$port,output_json=$json,
                sub_agent_run_id=COALESCE($sub,sub_agent_run_id),actual_sub_session_id=COALESCE($session,actual_sub_session_id),
                finished_at=CASE WHEN $port IS NULL THEN NULL ELSE $now END
            WHERE run_id=$rid AND node_id=$nid AND attempt=$attempt;
            """, ct, ("$port", firedPort), ("$json", outputJson), ("$sub", turn?.SubAgentRunId),
            ("$session", turn?.ActualSubSessionId), ("$now", nowMs), ("$rid", run.RunId),
            ("$nid", nodeSpec.NodeId), ("$attempt", attempt));

        // 1. 写入验证审计记录
        await ExecAsync(conn, tx, """
            INSERT INTO pipeline_node_verifications (
                verification_id, run_id, node_id, loop_index, l1_results_json,
                final_decision, next_node_status, reason_code, summary,
                feedback_to_subagent, question_for_human, was_downgraded, created_at)
            VALUES ($vid, $rid, $nid, $loop, $l1, $dec, $nst, $rc, $sum, $fb, $q, $dg, $cat);
            """, ct,
            ("$vid", $"ver_{Guid.NewGuid():N}"[..24]),
            ("$rid", run.RunId),
            ("$nid", nodeSpec.NodeId),
            ("$loop", loopCount),
            ("$l1", JsonSerializer.Serialize(l1Results, PipelineDslJson.Options)),
            ("$dec", (int)outcome.FinalDecision),
            ("$nst", (int)outcome.NextNodeStatus),
            ("$rc", outcome.ReasonCode),
            ("$sum", outcome.Summary),
            ("$fb", outcome.FeedbackToSubAgent),
            ("$q", outcome.QuestionForHuman),
            ("$dg", outcome.WasDowngraded ? 1 : 0),
            ("$cat", nowMs));

        // 同时向节点对话流记录一条 checker 消息，方便用户在监控界面一眼看懂检查器为何暂停/继续/放行
        await AppendMessageInternalAsync(conn, tx, run.RunId, nodeSpec.NodeId, "checker", "checker",
            $"[{outcome.FinalDecision}] {outcome.Summary}" +
            (string.IsNullOrWhiteSpace(outcome.QuestionForHuman) ? "" : $"\n\n待确认：{outcome.QuestionForHuman}"),
            null, null, nowMs, ct);

        // 2. 更新节点状态
        await ExecAsync(conn, tx, """
            UPDATE pipeline_node_runs
            SET status = $st,
                verification_loop_count = $loop,
                consecutive_no_progress_count = $np,
                last_evidence_fingerprint = $fp,
                head_commit_sha = $headSha,
                last_reply = $reply,
                last_question_for_human = $q,
                last_verification_decision = $dec,
                last_verification_reason = $rc,
                last_verification_summary = $sum,
                next_eligible_at = $nextElig,
                updated_at = $uat
            WHERE run_id = $rid AND node_id = $nid;
            """, ct,
            ("$st", (int)outcome.NextNodeStatus),
            ("$loop", loopCount),
            ("$np", noProgress),
            ("$fp", evidenceFingerprint),
            ("$headSha", snapshot.HeadCommitSha ?? lease.HeadCommitSha),
            ("$reply", replyText),
            ("$q", outcome.QuestionForHuman),
            ("$dec", (int)outcome.FinalDecision),
            ("$rc", outcome.ReasonCode),
            ("$sum", outcome.Summary),
            ("$nextElig", nextEligibleMs),
            ("$uat", nowMs),
            ("$rid", run.RunId),
            ("$nid", nodeSpec.NodeId));

        await AppendEventInternalAsync(conn, tx, run.RunId, TaskPipelineEventTypes.VerificationCompleted, nodeSpec.NodeId, "checker",
            $"第 {loopCount} 轮校验结论：{outcome.FinalDecision}（{outcome.ReasonCode}）", nowMs, ct);

        // 3. 若校验通过（Handoff），生成或更新 HandoffEnvelope（仅向前向完成出口投递）
        if (outcome.FinalDecision == PipelineVerificationDecision.Handoff)
        {
            var toNodeIds = run.Definition!.Edges
                .Where(e => e.FromNodeId == nodeSpec.NodeId && string.Equals(e.EffectiveSourcePort, firedPort, StringComparison.OrdinalIgnoreCase))
                .Select(e => e.ToNodeId)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            var handoffStatus = outcome.NextNodeStatus == PipelineNodeLifecycleStatus.AwaitingHandoffApproval
                ? "awaiting_approval"
                : "committed";
            var handoffId = $"ho_{run.RunId}_{nodeSpec.NodeId}";
            var summaryMd = Truncate(replyText, 4000);
            var context = ExpressionContext(run, nodeSpec.NodeId, BuildOperatorInputText(run, CollectUpstreamHandoffs(run, nodeSpec.NodeId)));
            var defaultDownstream = PipelineTemplateRenderer.Render(nodeSpec.HandoffContract.DefaultDownstreamPrompt ?? "", context);
            var l1Passed = l1Failure is null && gate.L1Checks.Any(c => c.Required);

            await ExecAsync(conn, tx, """
                INSERT INTO pipeline_handoff_envelopes (
                    handoff_id, run_id, from_node_id, to_node_ids_json, version, status,
                    summary_markdown, git_branch_name, base_commit_sha, head_commit_sha,
                    changed_files_json, diff_summary, l1_passed, l2_decision, loop_count,
                    downstream_context_mode, downstream_message_md, edited_by, updated_at)
                VALUES ($hid, $rid, $from, $to, 1, $st, $sum, $br, $base, $head, $files, $diff, $l1, $l2, $loop, $mode, $dmsg, 'system', $uat)
                ON CONFLICT(run_id, from_node_id) DO UPDATE SET
                    version = version + 1,
                    to_node_ids_json = excluded.to_node_ids_json,
                    downstream_context_mode = excluded.downstream_context_mode,
                    downstream_message_md = excluded.downstream_message_md,
                    edited_by = NULL,
                    status = excluded.status,
                    summary_markdown = excluded.summary_markdown,
                    head_commit_sha = excluded.head_commit_sha,
                    changed_files_json = excluded.changed_files_json,
                    diff_summary = excluded.diff_summary,
                    l1_passed = excluded.l1_passed,
                    l2_decision = excluded.l2_decision,
                    loop_count = excluded.loop_count,
                    updated_at = excluded.updated_at;
                """, ct,
                ("$hid", handoffId),
                ("$rid", run.RunId),
                ("$from", nodeSpec.NodeId),
                ("$to", JsonSerializer.Serialize(toNodeIds)),
                ("$st", handoffStatus),
                ("$sum", summaryMd),
                ("$br", snapshot.GitBranchName ?? lease.GitBranchName),
                ("$base", snapshot.BaseCommitSha ?? lease.BaseCommitSha),
                ("$head", snapshot.HeadCommitSha ?? lease.HeadCommitSha),
                ("$files", JsonSerializer.Serialize(snapshot.ChangedFiles)),
                ("$diff", snapshot.DiffSummary),
                ("$l1", l1Passed ? 1 : 0),
                ("$l2", (int)outcome.FinalDecision),
                ("$loop", loopCount),
                ("$mode", nodeSpec.HandoffContract.DownstreamContextMode),
                ("$dmsg", defaultDownstream),
                ("$uat", nowMs));

            await AppendEventInternalAsync(conn, tx, run.RunId,
                handoffStatus == "committed" ? TaskPipelineEventTypes.HandoffCommitted : TaskPipelineEventTypes.NodeAwaitingHandoffApproval,
                nodeSpec.NodeId, "system",
                handoffStatus == "committed"
                    ? $"节点「{nodeSpec.Title}」已完成并自动交接下游"
                    : $"节点「{nodeSpec.Title}」已完成校验，等待人工审批交接包",
                nowMs, ct);

            if (outcome.NextNodeStatus == PipelineNodeLifecycleStatus.Completed)
            {
                var exhausted = await SettlePortAsync(conn, tx, run.Definition!, run.RunId, nodeSpec.NodeId, firedPort!, nowMs, ct);
                if (exhausted.HasValue)
                    outcome = outcome with { NextNodeStatus = exhausted.Value, ReasonCode = "loop.exhausted",
                        FinalDecision = exhausted == PipelineNodeLifecycleStatus.Failed ? PipelineVerificationDecision.Abort : PipelineVerificationDecision.NeedHuman };
            }
        }
        else if (outcome.NextNodeStatus == PipelineNodeLifecycleStatus.AwaitingHumanInput)
        {
            await AppendEventInternalAsync(conn, tx, run.RunId, TaskPipelineEventTypes.NodeAwaitingHumanInput, nodeSpec.NodeId, "checker",
                $"节点「{nodeSpec.Title}」暂停等待人工介入：{outcome.QuestionForHuman ?? outcome.Summary}", nowMs, ct);
        }
        else if (outcome.NextNodeStatus == PipelineNodeLifecycleStatus.Failed && run.Definition is not null)
        {
            await SettlePortAsync(conn, tx, run.Definition, run.RunId, nodeSpec.NodeId, "failed", nowMs, ct);
        }

        await RecomputeRunStatusInternalAsync(conn, tx, run.Definition, run.RunId, nowMs, ct);
        await tx.CommitAsync(ct);
        return outcome;
    }

    private async Task ExecuteNodeHooksAsync(
        TaskPipelineRunRecord run,
        PipelineNodeSpec nodeSpec,
        string lifecycleEvent,
        string actor,
        CancellationToken ct)
    {
        if (nodeSpec.Hooks.Count == 0)
            return;

        var matched = nodeSpec.Hooks
            .Where(h => h.Enabled && string.Equals(h.LifecycleEvent, lifecycleEvent, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (matched.Length == 0)
            return;

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var eventsToEmit = new List<string>();
        foreach (var hook in matched)
        {
            await AppendEventInternalAsync(conn, tx, run.RunId, TaskPipelineEventTypes.HookExecuted, nodeSpec.NodeId, actor,
                $"已触发组件 Hook `{hook.HookId}`（{lifecycleEvent} -> {hook.Action}）", nowMs, ct);

            if (string.Equals(hook.Action, "emitEvent", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(hook.EventType))
            {
                eventsToEmit.Add(hook.EventType.Trim());
                await AppendEventInternalAsync(conn, tx, run.RunId, TaskPipelineEventTypes.CustomEventEmitted, nodeSpec.NodeId, actor,
                    $"组件 Hook 发射自定义事件 `{hook.EventType.Trim()}`", nowMs, ct);
            }
        }

        await tx.CommitAsync(ct);

        foreach (var eventType in eventsToEmit)
        {
            try
            {
                await DispatchStartAsync(run, new PipelineTriggerEventEnvelope
                {
                    SourceKind = PipelineTriggerSourceKind.InternalDomain,
                    SourceAdapter = "component_hook",
                    EventType = eventType,
                    WorkspaceId = run.WorkspaceId,
                    IdempotencyKey = $"hook:{run.RunId}:{nodeSpec.NodeId}:{lifecycleEvent}:{eventType}:{nowMs}",
                    ActorKind = "hook",
                    ActorId = actor,
                    TaskId = run.TaskId,
                    PayloadJson = JsonSerializer.Serialize(new { runId = run.RunId, nodeId = nodeSpec.NodeId, lifecycleEvent, eventType })
                }, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[TaskPipeline] Hook event emit failed for {EventType}", eventType);
            }
        }
    }

    private static async Task RecomputeRunStatusInternalAsync(
        DbConnection conn,
        DbTransaction tx,
        PipelineGraphDocument? def,
        string runId,
        long nowMs,
        CancellationToken ct)
    {
        // A retry, resume or rollback cannot reactivate an already concluded task.
        await using (var guard = conn.CreateCommand())
        {
            guard.Transaction = tx;
            guard.CommandText = """
                SELECT t.status FROM pipeline_runs r JOIN workspace_tasks t
                  ON r.task_id=t.task_id AND r.workspace_id=t.workspace_id WHERE r.run_id=$rid
                """;
            AddParam(guard, "$rid", runId);
            if (await guard.ExecuteScalarAsync(ct) is long value &&
                (TaskStateMachine.IsHistoryOnly((WorkspaceTaskStatus)value) || (WorkspaceTaskStatus)value == WorkspaceTaskStatus.Completed))
                throw new InvalidOperationException("任务已结束，不能重启工作流。");
        }
        var nodeMap = new Dictionary<string, PipelineNodeLifecycleStatus>(StringComparer.Ordinal);
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT node_id, status FROM pipeline_node_runs WHERE run_id = $rid;";
            AddParam(cmd, "$rid", runId);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                nodeMap[reader.GetString(0)] = (PipelineNodeLifecycleStatus)reader.GetInt32(1);
        }

        var nodeStatuses = nodeMap.Values.ToList();
        TaskPipelineRunStatus nextRunStatus;
        long? completedAt = null;
        if (nodeStatuses.All(s => s is PipelineNodeLifecycleStatus.Completed or PipelineNodeLifecycleStatus.Skipped))
        {
            nextRunStatus = TaskPipelineRunStatus.Completed;
            completedAt = nowMs;
        }
        else if (nodeStatuses.Any(s => s is PipelineNodeLifecycleStatus.Running or PipelineNodeLifecycleStatus.Ready
            or PipelineNodeLifecycleStatus.Claimed or PipelineNodeLifecycleStatus.Verifying or PipelineNodeLifecycleStatus.Deferred))
        {
            nextRunStatus = TaskPipelineRunStatus.Active;
        }
        else if (nodeStatuses.Any(s => s == PipelineNodeLifecycleStatus.AwaitingHumanInput))
        {
            nextRunStatus = TaskPipelineRunStatus.AwaitingHumanInput;
        }
        else if (nodeStatuses.Any(s => s is PipelineNodeLifecycleStatus.AwaitingStartApproval or PipelineNodeLifecycleStatus.AwaitingHandoffApproval))
        {
            nextRunStatus = TaskPipelineRunStatus.AwaitingApproval;
        }
        else if (nodeStatuses.Any(s => s == PipelineNodeLifecycleStatus.Paused))
        {
            nextRunStatus = TaskPipelineRunStatus.Paused;
        }
        else if (nodeStatuses.Any(s => s == PipelineNodeLifecycleStatus.Failed))
        {
            // 若某个节点失败但已被 failed 出口路由到后续已完成节点，视为已接管完工
            var takenEdges = (await ReadCurrentEdgesAsync(conn, tx, runId, ct)).Where(e => e.Decision == nameof(PipelineEdgeDecision.Taken)).Select(e => e.EdgeId).ToHashSet();
            var failedHandled = def is not null && nodeMap
                .Where(kv => kv.Value == PipelineNodeLifecycleStatus.Failed)
                .All(kv => def.Edges.Any(e =>
                    takenEdges.Contains(e.EdgeId) && e.FromNodeId == kv.Key
                    && string.Equals(e.EffectiveSourcePort, PipelineEdgeOutcomes.Failed, StringComparison.OrdinalIgnoreCase)
                    && nodeMap.TryGetValue(e.ToNodeId, out var ts)
                    && ts == PipelineNodeLifecycleStatus.Completed)) && nodeStatuses.All(s => s is PipelineNodeLifecycleStatus.Completed or PipelineNodeLifecycleStatus.Failed or PipelineNodeLifecycleStatus.Skipped);
            // A handled failure can finish routing. task_workflow_ready separately requires
            // successful nodes for every required slot, including the handled branch.
            if (failedHandled)
            {
                nextRunStatus = TaskPipelineRunStatus.Completed;
                completedAt = nowMs;
            }
            else
            {
                nextRunStatus = TaskPipelineRunStatus.Failed;
            }
        }
        else
        {
            nextRunStatus = TaskPipelineRunStatus.Active;
        }

        await ExecAsync(conn, tx, "UPDATE pipeline_runs SET status = $st, updated_at = $uat, completed_at = $cat WHERE run_id = $rid AND status NOT IN ($paused,$cancelled);",
            ct, ("$paused",(int)TaskPipelineRunStatus.Paused), ("$cancelled",(int)TaskPipelineRunStatus.Cancelled), ("$st", (int)nextRunStatus), ("$uat", nowMs), ("$cat", completedAt), ("$rid", runId));
    }

    private static IReadOnlyList<TaskPipelineHandoffRecord> CollectUpstreamHandoffs(TaskPipelineRunRecord run, string nodeId)
    {
        var upstreamIds = run.Definition!.Edges
            .Where(e => e.ToNodeId == nodeId)
            .Select(e => e.FromNodeId)
            .ToHashSet(StringComparer.Ordinal);
        return run.Handoffs
            .Where(h => upstreamIds.Contains(h.FromNodeId) && h.ToNodeIds.Contains(nodeId) && h.Status == "committed")
            .Select(h =>
            {
                var edges = run.Definition.Edges.Where(e => e.FromNodeId == h.FromNodeId && e.ToNodeId == nodeId
                    && run.EdgeDecisions.Any(d => d.EdgeId == e.EdgeId && d.Decision == nameof(PipelineEdgeDecision.Taken)));
                var context = ExpressionContext(run, nodeId, h.SummaryMarkdown);
                var instructions = edges.Where(e => !string.IsNullOrWhiteSpace(e.HandoffTemplate))
                    .Select(e => PipelineTemplateRenderer.Render(e.HandoffTemplate!, context));
                return h with { DownstreamMessageMarkdown = string.Join("\n", instructions.Prepend(h.DownstreamMessageMarkdown).Where(t => t.Length > 0)) };
            })
            .ToArray();
    }

    private static string BuildNodeExecutionPrompt(
        TaskPipelineRunRecord run,
        PipelineNodeSpec node,
        IReadOnlyList<TaskPipelineHandoffRecord> upstreamHandoffs,
        WorkspaceIsolationLease lease)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# 流水线节点任务：{node.Title} (`{node.NodeId}`)");
        sb.AppendLine($"- 流水线：{run.Title} (`{run.RunId}`)");
        sb.AppendLine($"- 隔离工作目录：`{lease.WorkingDirectoryPath}`（模式：{lease.EffectiveMode}{(lease.GitBranchName is not null ? $"，分支 `{lease.GitBranchName}`" : "")}）");
        sb.AppendLine($"- 节点目标：{node.Objective}");
        if (lease.EffectiveMode == WorkspaceIsolationMode.DirectoryWeakIsolation)
        {
            sb.AppendLine("- 隔离环境说明：当前工作区未绑定 Git 仓库，已自动降级为独立隔离目录；请基于任务输入直接在本目录内创建/修改产物文件并完成自测。若任务明确要求修改某外部仓库代码而目录内尚未提供，请说明缺失的仓库路径或输入。");
        }

        if (!string.IsNullOrWhiteSpace(run.InputPayloadJson))
        {
            sb.AppendLine();
            sb.AppendLine("## 流水线初始输入");
            sb.AppendLine(run.InputPayloadJson);
        }
        else
        {
            var fallbackInitialPrompt = ExtractEntryNodeUserPrompt(run);
            if (!string.IsNullOrWhiteSpace(fallbackInitialPrompt))
            {
                sb.AppendLine();
                sb.AppendLine("## 流水线初始输入");
                sb.AppendLine(fallbackInitialPrompt);
            }
        }

        if (upstreamHandoffs.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## 上游节点交接包（Handoff Context）");
            foreach (var h in upstreamHandoffs)
            {
                sb.AppendLine($"### 来自 `{h.FromNodeId}`（v{h.Version}）");
                if (!string.IsNullOrWhiteSpace(h.GitBranchName))
                    sb.AppendLine($"- Git 分支：`{h.GitBranchName}`，提交：`{h.HeadCommitSha ?? "n/a"}`");
                if (h.ChangedFiles.Count > 0)
                    sb.AppendLine($"- 变更文件：{string.Join(", ", h.ChangedFiles)}");
                if (string.Equals(h.DownstreamContextMode, "replace", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(h.DownstreamMessageMarkdown))
                {
                    sb.AppendLine(h.DownstreamMessageMarkdown);
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(h.SummaryMarkdown))
                        sb.AppendLine(h.SummaryMarkdown);
                    if (!string.IsNullOrWhiteSpace(h.DownstreamMessageMarkdown))
                    {
                        sb.AppendLine();
                        sb.AppendLine("**附加交接指令**：");
                        sb.AppendLine(h.DownstreamMessageMarkdown);
                    }
                }
            }
        }

        return sb.ToString();
    }

    private static async Task<TaskPipelineRunRecord?> GetRunInternalAsync(DbConnection conn, string runId, CancellationToken ct)
    {
        TaskPipelineRunRecord? run = null;
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT run_id, graph_id, revision_id, workspace_id, task_id, root_session_id,
                       title, status, definition_json, input_payload_json, trigger_event_id,
                       created_by, created_at, updated_at, completed_at,
                       default_node_route_key, default_checker_route_key, trigger_depth, correlation_id
                FROM pipeline_runs WHERE run_id = $rid;
                """;
            AddParam(cmd, "$rid", runId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) return null;

            var defJson = r.GetString(8);
            var def = ReadStoredGraph(defJson);
            run = new TaskPipelineRunRecord
            {
                RunId = r.GetString(0),
                GraphId = r.GetString(1),
                RevisionId = r.GetString(2),
                WorkspaceId = r.GetString(3),
                TaskId = r.IsDBNull(4) ? null : r.GetString(4),
                RootSessionId = r.GetString(5),
                Title = r.GetString(6),
                Status = (TaskPipelineRunStatus)r.GetInt32(7),
                Definition = def,
                InputPayloadJson = r.IsDBNull(9) ? null : r.GetString(9),
                TriggerEventId = r.IsDBNull(10) ? null : r.GetString(10),
                CreatedBy = r.GetString(11),
                CreatedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(12)),
                UpdatedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(13)),
                CompletedAtUtc = r.IsDBNull(14) ? null : DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(14)),
                DefaultNodeRouteKey = r.IsDBNull(15) ? null : r.GetString(15),
                DefaultCheckerRouteKey = r.IsDBNull(16) ? null : r.GetString(16),
                TriggerDepth = r.GetInt32(17),
                CorrelationId = r.IsDBNull(18) ? null : r.GetString(18)
            };
        }

        // Messages by node
        var messagesByNode = new Dictionary<string, List<TaskPipelineNodeMessageRecord>>(StringComparer.Ordinal);
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT message_id, run_id, node_id, role, author_id, content, reasoning, tool_calls_json, created_at
                FROM pipeline_node_messages WHERE run_id = $rid ORDER BY created_at ASC;
                """;
            AddParam(cmd, "$rid", runId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var nid = r.GetString(2);
                if (!messagesByNode.TryGetValue(nid, out var list))
                    messagesByNode[nid] = list = [];
                list.Add(new TaskPipelineNodeMessageRecord
                {
                    MessageId = r.GetString(0),
                    RunId = r.GetString(1),
                    NodeId = nid,
                    Role = r.GetString(3),
                    AuthorId = r.GetString(4),
                    Content = r.GetString(5),
                    Reasoning = r.IsDBNull(6) ? null : r.GetString(6),
                    ToolCallsJson = r.IsDBNull(7) ? null : r.GetString(7),
                    CreatedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(8))
                });
            }
        }

        // Verifications by node
        var verificationsByNode = new Dictionary<string, List<TaskPipelineVerificationRecord>>(StringComparer.Ordinal);
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT verification_id, run_id, node_id, loop_index, l1_results_json, final_decision,
                       next_node_status, reason_code, summary, feedback_to_subagent, question_for_human,
                       was_downgraded, created_at
                FROM pipeline_node_verifications WHERE run_id = $rid ORDER BY loop_index ASC, created_at ASC;
                """;
            AddParam(cmd, "$rid", runId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var nid = r.GetString(2);
                if (!verificationsByNode.TryGetValue(nid, out var list))
                    verificationsByNode[nid] = list = [];
                var l1 = JsonSerializer.Deserialize<List<PipelineL1CheckResult>>(r.GetString(4), PipelineDslJson.Options) ?? [];
                list.Add(new TaskPipelineVerificationRecord
                {
                    VerificationId = r.GetString(0),
                    RunId = r.GetString(1),
                    NodeId = nid,
                    LoopIndex = r.GetInt32(3),
                    L1Results = l1,
                    FinalDecision = (PipelineVerificationDecision)r.GetInt32(5),
                    NextNodeStatus = (PipelineNodeLifecycleStatus)r.GetInt32(6),
                    ReasonCode = r.GetString(7),
                    Summary = r.GetString(8),
                    FeedbackToSubAgent = r.IsDBNull(9) ? null : r.GetString(9),
                    QuestionForHuman = r.IsDBNull(10) ? null : r.GetString(10),
                    WasDowngraded = r.GetInt32(11) != 0,
                    CreatedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(12))
                });
            }
        }

        // Nodes
        var nodes = new List<TaskPipelineNodeRunRecord>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT run_id, node_id, title, kind, status, approval_gate_mode, attempt,
                       verification_loop_count, consecutive_no_progress_count, last_evidence_fingerprint,
                       sub_session_id, lease_id, effective_isolation_mode, working_directory_path,
                       git_branch_name, base_commit_sha, head_commit_sha, last_reply, last_question_for_human,
                       last_verification_decision, last_verification_reason, last_verification_summary,
                       next_eligible_at, updated_at, a.fired_port, a.output_json, a.sub_agent_run_id,
                       a.actual_sub_session_id, a.started_at, a.finished_at, git_repository_root, shared_from_lease_id
                FROM pipeline_node_runs LEFT JOIN pipeline_node_attempts a USING(run_id,node_id,attempt)
                WHERE run_id = $rid;
                """;
            AddParam(cmd, "$rid", runId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var nid = r.GetString(1);
                nodes.Add(new TaskPipelineNodeRunRecord
                {
                    RunId = r.GetString(0),
                    NodeId = nid,
                    Title = r.GetString(2),
                    Kind = r.GetString(3),
                    Status = (PipelineNodeLifecycleStatus)r.GetInt32(4),
                    ApprovalGateMode = (PipelineApprovalGateMode)r.GetInt32(5),
                    Attempt = r.GetInt32(6),
                    VerificationLoopCount = r.GetInt32(7),
                    ConsecutiveNoProgressCount = r.GetInt32(8),
                    LastEvidenceFingerprint = r.IsDBNull(9) ? null : r.GetString(9),
                    SubSessionId = r.IsDBNull(10) ? null : r.GetString(10),
                    GitRepositoryRoot = r.IsDBNull(30) ? null : r.GetString(30),
                    SharedFromLeaseId = r.IsDBNull(31) ? null : r.GetString(31),
                    LeaseId = r.IsDBNull(11) ? null : r.GetString(11),
                    EffectiveIsolationMode = r.IsDBNull(12) ? null : (WorkspaceIsolationMode)r.GetInt32(12),
                    WorkingDirectoryPath = r.IsDBNull(13) ? null : r.GetString(13),
                    GitBranchName = r.IsDBNull(14) ? null : r.GetString(14),
                    BaseCommitSha = r.IsDBNull(15) ? null : r.GetString(15),
                    HeadCommitSha = r.IsDBNull(16) ? null : r.GetString(16),
                    LastReply = r.IsDBNull(17) ? null : r.GetString(17),
                    LastQuestionForHuman = r.IsDBNull(18) ? null : r.GetString(18),
                    LastVerificationDecision = r.IsDBNull(19) ? null : (PipelineVerificationDecision)r.GetInt32(19),
                    LastVerificationReason = r.IsDBNull(20) ? null : r.GetString(20),
                    LastVerificationSummary = r.IsDBNull(21) ? null : r.GetString(21),
                    NextEligibleAtUtc = r.IsDBNull(22) ? null : DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(22)),
                    UpdatedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(23)),
                    FiredPort = r.IsDBNull(24) ? null : r.GetString(24),
                    OutputJson = r.IsDBNull(25) ? null : r.GetString(25),
                    ActiveSubAgentRunId = r.IsDBNull(26) ? null : r.GetString(26),
                    ActualSubSessionId = r.IsDBNull(27) ? null : r.GetString(27),
                    StartedAtUtc = r.IsDBNull(28) ? null : DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(28)),
                    FinishedAtUtc = r.IsDBNull(29) ? null : DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(29)),
                    Messages = messagesByNode.TryGetValue(nid, out var ms) ? ms : Array.Empty<TaskPipelineNodeMessageRecord>(),
                    Verifications = verificationsByNode.TryGetValue(nid, out var vs) ? vs : Array.Empty<TaskPipelineVerificationRecord>()
                });
            }
        }

        run = run with { EdgeDecisions = await ReadCurrentEdgesAsync(conn, null, runId, ct) };

        // Preserve definition node order
        if (run.Definition is not null)
        {
            var order = run.Definition.Nodes.Select((n, idx) => (n.NodeId, idx)).ToDictionary(x => x.NodeId, x => x.idx, StringComparer.Ordinal);
            nodes = nodes.OrderBy(n => order.TryGetValue(n.NodeId, out var i) ? i : int.MaxValue).ToList();
        }

        // Handoffs & revisions
        var revisionsByHandoff = new Dictionary<string, List<TaskPipelineHandoffRevisionRecord>>(StringComparer.Ordinal);
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT r.handoff_id, r.version, r.edited_by, r.downstream_context_mode, r.message_markdown, r.comment, r.created_at
                FROM pipeline_handoff_revisions r
                INNER JOIN pipeline_handoff_envelopes h ON h.handoff_id = r.handoff_id
                WHERE h.run_id = $rid ORDER BY r.version ASC;
                """;
            AddParam(cmd, "$rid", runId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var hid = r.GetString(0);
                if (!revisionsByHandoff.TryGetValue(hid, out var list))
                    revisionsByHandoff[hid] = list = [];
                list.Add(new TaskPipelineHandoffRevisionRecord
                {
                    HandoffId = hid,
                    Version = r.GetInt32(1),
                    EditedBy = r.GetString(2),
                    DownstreamContextMode = r.GetString(3),
                    MessageMarkdown = r.GetString(4),
                    Comment = r.IsDBNull(5) ? null : r.GetString(5),
                    CreatedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(6))
                });
            }
        }

        var handoffs = new List<TaskPipelineHandoffRecord>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT handoff_id, run_id, from_node_id, to_node_ids_json, version, status,
                       summary_markdown, git_branch_name, base_commit_sha, head_commit_sha,
                       changed_files_json, diff_summary, l1_passed, l2_decision, loop_count,
                       downstream_context_mode, downstream_message_md, edited_by, updated_at
                FROM pipeline_handoff_envelopes WHERE run_id = $rid ORDER BY updated_at ASC;
                """;
            AddParam(cmd, "$rid", runId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var hid = r.GetString(0);
                handoffs.Add(new TaskPipelineHandoffRecord
                {
                    HandoffId = hid,
                    RunId = r.GetString(1),
                    FromNodeId = r.GetString(2),
                    ToNodeIds = JsonSerializer.Deserialize<string[]>(r.GetString(3)) ?? Array.Empty<string>(),
                    Version = r.GetInt32(4),
                    Status = r.GetString(5),
                    SummaryMarkdown = r.GetString(6),
                    GitBranchName = r.IsDBNull(7) ? null : r.GetString(7),
                    BaseCommitSha = r.IsDBNull(8) ? null : r.GetString(8),
                    HeadCommitSha = r.IsDBNull(9) ? null : r.GetString(9),
                    ChangedFiles = JsonSerializer.Deserialize<string[]>(r.GetString(10)) ?? Array.Empty<string>(),
                    DiffSummary = r.GetString(11),
                    L1Passed = r.GetInt32(12) != 0,
                    L2Decision = (PipelineVerificationDecision)r.GetInt32(13),
                    LoopCount = r.GetInt32(14),
                    DownstreamContextMode = r.GetString(15),
                    DownstreamMessageMarkdown = r.GetString(16),
                    EditedBy = r.IsDBNull(17) ? null : r.GetString(17),
                    UpdatedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(18)),
                    Revisions = revisionsByHandoff.TryGetValue(hid, out var revs) ? revs : Array.Empty<TaskPipelineHandoffRevisionRecord>()
                });
            }
        }

        // Events
        var events = new List<TaskPipelineEventRecord>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT event_id, run_id, sequence, event_type, node_id, actor, summary, occurred_at
                FROM pipeline_events WHERE run_id = $rid ORDER BY sequence ASC LIMIT 200;
                """;
            AddParam(cmd, "$rid", runId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                events.Add(new TaskPipelineEventRecord
                {
                    EventId = r.GetString(0),
                    RunId = r.GetString(1),
                    Sequence = r.GetInt64(2),
                    EventType = r.GetString(3),
                    NodeId = r.IsDBNull(4) ? null : r.GetString(4),
                    Actor = r.GetString(5),
                    Summary = r.GetString(6),
                    OccurredAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(7))
                });
            }
        }

        var sources = nodes.ToDictionary(n => n.NodeId, StringComparer.Ordinal);
        return run with { Nodes = nodes, Handoffs = handoffs.Select(h =>
            h.Status != "superseded" && sources.TryGetValue(h.FromNodeId, out var source)
                ? h with { FiredPort = source.FiredPort, OutputJson = source.OutputJson } : h).ToArray(), Events = events };
    }

    private static TaskPipelineDefinitionRecord ReadDefinition(DbDataReader r)
    {
        var json = r.GetString(6);
        var doc = ReadStoredGraph(json);
        return new TaskPipelineDefinitionRecord
        {
            GraphId = r.GetString(0),
            WorkspaceId = r.GetString(1),
            Title = r.GetString(2),
            Objective = r.GetString(3),
            CurrentRevision = r.GetInt32(4),
            RevisionId = r.GetString(5),
            DefinitionJson = json,
            DefinitionYaml = PipelineYamlConverter.ToYaml(doc),
            Document = doc,
            CreatedBy = r.GetString(7),
            CreatedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(8)),
            UpdatedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(9))
        };
    }

    private static async Task UpsertTriggerInternalAsync(
        DbConnection conn,
        DbTransaction tx,
        TaskPipelineTriggerRecord trigger,
        CancellationToken ct)
    {
        await ExecAsync(conn, tx, """
            INSERT INTO pipeline_triggers (
                workspace_id, trigger_id, graph_id, source_kind, source_adapter,
                event_type, filter_json, enabled, updated_at)
            VALUES ($ws, $tid, $gid, $sk, $sa, $et, $fj, $en, $uat)
            ON CONFLICT(workspace_id, trigger_id) DO UPDATE SET
                graph_id = excluded.graph_id,
                source_kind = excluded.source_kind,
                source_adapter = excluded.source_adapter,
                event_type = excluded.event_type,
                filter_json = excluded.filter_json,
                enabled = excluded.enabled,
                updated_at = excluded.updated_at;
            """, ct,
            ("$ws", trigger.WorkspaceId),
            ("$tid", trigger.TriggerId),
            ("$gid", trigger.GraphId),
            ("$sk", (int)trigger.SourceKind),
            ("$sa", trigger.SourceAdapter),
            ("$et", trigger.EventType),
            ("$fj", JsonSerializer.Serialize(trigger.Filter)),
            ("$en", trigger.Enabled ? 1 : 0),
            ("$uat", trigger.UpdatedAtUtc.ToUnixTimeMilliseconds()));
    }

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

    private static bool MatchesFilter(IReadOnlyDictionary<string, string> filter, IReadOnlyDictionary<string, string> attrs)
    {
        foreach (var (key, expected) in filter)
        {
            if (!attrs.TryGetValue(key, out var actual))
                return false;
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    private static string ComputeEvidenceFingerprint(
        string snapshotFp,
        IReadOnlyList<PipelineL1CheckResult> l1Results,
        string replyText)
    {
        var sb = new StringBuilder();
        sb.Append(snapshotFp).Append('|');
        foreach (var r in l1Results)
            sb.Append(r.CheckId).Append('=').Append(r.Passed).Append(':').Append(r.ExitCode).Append(';');
        sb.Append('|').Append(Truncate(replyText, 512));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    private static string BuildOperatorInputText(TaskPipelineRunRecord run, IReadOnlyList<TaskPipelineHandoffRecord> upstream)
    {
        var sb = new StringBuilder();
        if (upstream.Count > 0)
        {
            foreach (var h in upstream)
            {
                if (!string.IsNullOrWhiteSpace(h.SummaryMarkdown))
                    sb.AppendLine(h.SummaryMarkdown);
                if (!string.IsNullOrWhiteSpace(h.DownstreamMessageMarkdown))
                    sb.AppendLine(h.DownstreamMessageMarkdown);
            }
        }
        if (sb.Length == 0 && !string.IsNullOrWhiteSpace(run.InputPayloadJson))
            sb.AppendLine(run.InputPayloadJson);
        if (sb.Length == 0)
            sb.AppendLine(run.Title);
        return sb.ToString().Trim();
    }

    private async Task<bool> CompleteDeterministicOrBranchComponentAsync(
        TaskPipelineRunRecord run,
        PipelineNodeSpec nodeSpec,
        WorkspaceIsolationLease lease,
        bool succeeded,
        string firedPort,
        string summaryText,
        string reasonCode,
        string? outputJson,
        CancellationToken ct)
    {
        await RecordNodeTurnMessageAsync(run.RunId, nodeSpec.NodeId, summaryText, null, null, ct);
        var snap = await _isolation.CaptureSnapshotAsync(lease, commitChanges: false, null, ct);

        if (!succeeded)
        {
            var failOutcome = new PipelineVerificationOutcome
            {
                FinalDecision = PipelineVerificationDecision.Abort,
                NextNodeStatus = PipelineNodeLifecycleStatus.Failed,
                ShouldContinueLoop = false,
                ReasonCode = reasonCode,
                Summary = summaryText
            };
            await PersistVerificationAndTransitionAsync(
                run, nodeSpec, lease, snap, summaryText, 1, 0, reasonCode,
                Array.Empty<PipelineL1CheckResult>(), failOutcome, ct, "failed", outputJson);
            await ExecuteNodeHooksAsync(run, nodeSpec, "onFailed", "system", ct);
            return true;
        }

        var nextStatus = nodeSpec.ApprovalGateMode is PipelineApprovalGateMode.ApproveBeforeHandoff or PipelineApprovalGateMode.ApproveBoth
            ? PipelineNodeLifecycleStatus.AwaitingHandoffApproval
            : PipelineNodeLifecycleStatus.Completed;
        var okOutcome = new PipelineVerificationOutcome
        {
            FinalDecision = PipelineVerificationDecision.Handoff,
            NextNodeStatus = nextStatus,
            ShouldContinueLoop = false,
            ReasonCode = reasonCode,
            Summary = summaryText
        };
        var settlement = await PersistVerificationAndTransitionAsync(
            run, nodeSpec, lease, snap, summaryText, 1, 0, reasonCode,
            Array.Empty<PipelineL1CheckResult>(), okOutcome, ct, firedPort, outputJson);
        var lifecycle = settlement?.NextNodeStatus switch
        {
            PipelineNodeLifecycleStatus.Completed => "onCompleted",
            PipelineNodeLifecycleStatus.Failed => "onFailed",
            PipelineNodeLifecycleStatus.AwaitingHumanInput => "onNeedHuman",
            _ => null
        };
        if (lifecycle is not null) await ExecuteNodeHooksAsync(run, nodeSpec, lifecycle, "system", ct);
        return true;
    }

    private async Task<int> IncrementRunCounterAsync(TaskPipelineNodeRunRecord node, string counterKey, int increment, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var runId = node.RunId;
        await using (var receipt = conn.CreateCommand())
        {
            receipt.Transaction = tx;
            receipt.CommandText = "SELECT counter_value FROM pipeline_node_attempts WHERE run_id=$rid AND node_id=$nid AND attempt=$attempt";
            AddParam(receipt, "$rid", runId);
            AddParam(receipt, "$nid", node.NodeId);
            AddParam(receipt, "$attempt", node.Attempt);
            if (await receipt.ExecuteScalarAsync(ct) is long previous) return checked((int)previous);
        }
        int current = 0;
        await using (var q = conn.CreateCommand())
        {
            q.Transaction = tx;
            q.CommandText = "SELECT current_value FROM pipeline_run_counters WHERE run_id = $rid AND counter_key = $ck;";
            AddParam(q, "$rid", runId);
            AddParam(q, "$ck", counterKey);
            var scalar = await q.ExecuteScalarAsync(ct);
            if (scalar is not null && scalar != DBNull.Value)
                current = Convert.ToInt32(scalar, CultureInfo.InvariantCulture);
        }

        var nextVal = current + increment;
        await ExecAsync(conn, tx, """
            INSERT INTO pipeline_run_counters (run_id, counter_key, current_value, updated_at)
            VALUES ($rid, $ck, $val, $uat)
            ON CONFLICT(run_id, counter_key) DO UPDATE SET
                current_value = excluded.current_value,
                updated_at = excluded.updated_at;
            """, ct, ("$rid", runId), ("$ck", counterKey), ("$val", nextVal), ("$uat", nowMs));
        await ExecAsync(conn, tx, "UPDATE pipeline_node_attempts SET counter_value=$v WHERE run_id=$rid AND node_id=$nid AND attempt=$attempt",
            ct, ("$v", nextVal), ("$rid", runId), ("$nid",node.NodeId), ("$attempt",node.Attempt));
        await tx.CommitAsync(ct);
        return nextVal;
    }

    private async Task<int> GetRunCounterAsync(string runId, string counterKey, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await using var q = conn.CreateCommand();
        q.CommandText = "SELECT current_value FROM pipeline_run_counters WHERE run_id = $rid AND counter_key = $ck;";
        AddParam(q, "$rid", runId);
        AddParam(q, "$ck", counterKey);
        var scalar = await q.ExecuteScalarAsync(ct);
        return scalar is null || scalar == DBNull.Value ? 0 : Convert.ToInt32(scalar, CultureInfo.InvariantCulture);
    }

    private async Task<(bool Matched, string Detail)> EvaluateConditionComponentAsync(
        TaskPipelineRunRecord run,
        PipelineNodeSpec nodeSpec,
        IReadOnlyList<TaskPipelineHandoffRecord> upstream,
        CancellationToken ct)
    {
        var cfg = nodeSpec.Config;
        if (cfg.TryGetValue("expression", out var expression) && !string.IsNullOrWhiteSpace(expression))
            return (PipelineTemplateRenderer.EvaluateCondition(expression, ExpressionContext(run, nodeSpec.NodeId, BuildOperatorInputText(run, upstream))), expression);
        var op = cfg.TryGetValue("operator", out var opVal) && !string.IsNullOrWhiteSpace(opVal) ? opVal.Trim() : "contains";
        var field = cfg.TryGetValue("field", out var fVal) && !string.IsNullOrWhiteSpace(fVal) ? fVal.Trim() : "upstream";
        var expected = cfg.TryGetValue("value", out var vVal) ? vVal : string.Empty;

        if (field.StartsWith("counter:", StringComparison.OrdinalIgnoreCase))
        {
            var ck = field["counter:".Length..].Trim();
            var actualNum = await GetRunCounterAsync(run.RunId, ck, ct);
            var targetNum = int.TryParse(expected, out var n) ? n : 0;
            var ok = op.ToLowerInvariant() switch
            {
                "gte" or ">=" => actualNum >= targetNum,
                "gt" or ">" => actualNum > targetNum,
                "lte" or "<=" => actualNum <= targetNum,
                "lt" or "<" => actualNum < targetNum,
                "equals" or "==" => actualNum == targetNum,
                _ => actualNum >= targetNum
            };
            return (ok, $"counter `{ck}` ({actualNum}) {op} {targetNum}");
        }

        var subject = string.Equals(field, "input", StringComparison.OrdinalIgnoreCase)
            ? (run.InputPayloadJson ?? string.Empty)
            : BuildOperatorInputText(run, upstream);

        var matched = op.ToLowerInvariant() switch
        {
            "equals" or "==" => string.Equals(subject.Trim(), expected.Trim(), StringComparison.OrdinalIgnoreCase),
            "notcontains" => !subject.Contains(expected, StringComparison.OrdinalIgnoreCase),
            "regex" => Regex.IsMatch(subject, expected, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2)),
            _ => subject.Contains(expected, StringComparison.OrdinalIgnoreCase)
        };
        return (matched, $"`{field}` {op} `{Truncate(expected, 60)}`");
    }

    private static readonly ToolDescriptor HostCodeTool = new()
    {
        ToolId = "pipeline_host_code", Name = "pipeline_host_code",
        Description = "在宿主机上执行工作流作者提供的任意脚本或命令，具有宿主进程的系统权限。摘要仅用于核对内容，不能证明安全。",
        Category = ToolCategory.Execute, PermissionLevel = PuddingCode.Models.ToolPermissionLevel.High,
        Safety = ToolSafetyFlags.RequiresShell | ToolSafetyFlags.RequiresFileWrite | ToolSafetyFlags.Destructive
    };

    // 运行可能来自定时、事件、子流程或旧快照。不能信任请求中自报的 actor 或节点审批模式。
    private async Task<string?> HostCodeBlockReasonAsync(TaskPipelineRunRecord run, PipelineNodeSpec node,
        WorkspaceIsolationLease lease, string language, string code, int timeoutSeconds, CancellationToken ct,
        string? checkId = null)
    {
        if (!PipelineNodeIds.IsValid(node.NodeId)) return PipelineNodeIds.Error;
        if (!bool.TryParse(_configuration?["Pipelines:AllowHostCodeExecution"], out var enabled) || !enabled)
            return "管理员未启用工作流在本机执行代码。请移除脚本或命令检查，或联系管理员。";
        if (_toolApproval is null) return "本机代码执行审批服务不可用，请联系管理员。";

        // CheckAsync 统一处理票据、规则和审计。审计参数绑定到本次运行与脚本内容，不持久化脚本原文或上游输入。
        var request = new ToolApprovalExecutionRequest
        {
            WorkspaceId = run.WorkspaceId, SessionId = run.RootSessionId, AgentInstanceId = "pipeline",
            UserId = run.CreatedBy, ToolId = HostCodeTool.ToolId, WorkingDirectory = lease.WorkingDirectoryPath,
            ActualArgumentsJson = JsonSerializer.Serialize(new
            {
                run.RunId, run.RevisionId, node.NodeId, lease.Attempt, checkId, language, timeoutSeconds,
                sha256 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(code)))
            })
        };
        ToolApprovalCheckResult result;
        try { result = await _toolApproval.CheckAsync(request, HostCodeTool, ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("工作流 {RunId} 节点 {NodeId} 代码审批异常：{ErrorType}",
                run.RunId, node.NodeId, ex.GetType().Name);
            return "代码审批服务暂不可用，请稍后重试。";
        }
        return result.Disposition switch
        {
            ToolApprovalDecision.DeferredDependency => "代码审批服务暂不可用，请稍后重试。",
            ToolApprovalDecision.NeedHuman => "本次代码执行需要人工批准，请联系管理员。",
            null or ToolApprovalDecision.Approved when result.IsApproved => null,
            _ => "本次代码执行未获批准，请检查脚本或命令并联系管理员。"
        };
    }

    private async Task<(bool Succeeded, string OutputMarkdown, string? OutputJson)> ExecuteCodeComponentAsync(
        TaskPipelineRunRecord run,
        PipelineNodeSpec nodeSpec,
        WorkspaceIsolationLease lease,
        IReadOnlyList<TaskPipelineHandoffRecord> upstream,
        CancellationToken ct)
    {
        var timer = Stopwatch.StartNew();
        var cfg = nodeSpec.Config;
        var lang = cfg.TryGetValue("language", out var l) && !string.IsNullOrWhiteSpace(l) ? l.Trim().ToLowerInvariant() : "python";
        var code = cfg.TryGetValue("code", out var c) ? c : string.Empty;
        if (string.IsNullOrWhiteSpace(code))
            return (false, "代码执行组件未配置 `code` 脚本内容。", null);

        var timeoutSec = cfg.TryGetValue("timeoutSeconds", out var ts) && int.TryParse(ts, out var s) ? Math.Clamp(s, 5, 300) : 60;
        if (lang is not ("csharp" or "cs" or "c#" or "python" or "py"))
            return (false, "代码执行组件只支持 Python 和 C#。", null);
        if (await HostCodeBlockReasonAsync(run, nodeSpec, lease, lang, code, timeoutSec, ct) is { } reason)
            return (false, reason, null);

        ct.ThrowIfCancellationRequested();
        var execDir = Path.Combine(lease.WorkingDirectoryPath, ".pudding-codeexec", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(execDir);

        var inputFile = Path.Combine(execDir, "upstream_input.txt");
        await File.WriteAllTextAsync(inputFile, BuildOperatorInputText(run, upstream), Encoding.UTF8, ct);

        ProcessStartInfo psi;
        if (lang is "csharp" or "cs" or "c#")
        {
            var csproj = """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net10.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>enable</Nullable>
                  </PropertyGroup>
                </Project>
                """;
            await File.WriteAllTextAsync(Path.Combine(execDir, "Runner.csproj"), csproj, Encoding.UTF8, ct);
            await File.WriteAllTextAsync(Path.Combine(execDir, "Program.cs"), code, Encoding.UTF8, ct);
            psi = PipelineHostProcess.Create("dotnet", execDir);
            // SDK/NuGet 需要用户目录。仅提供本次执行的临时目录，避免继承宿主用户配置。
            foreach (var key in new[] { "DOTNET_CLI_HOME", "HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA" })
                psi.Environment[key] = execDir;
            // Windows 上 NuGet 从系统安装目录定位 SDK 的公共配置。
            foreach (var key in new[] { "ProgramFiles", "ProgramFiles(x86)" })
                if (Environment.GetEnvironmentVariable(key) is { } value) psi.Environment[key] = value;
            psi.Environment["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "false";
            psi.Environment["DOTNET_NOLOGO"] = "1";
            psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
            psi.ArgumentList.Add("run");
            psi.ArgumentList.Add("--no-launch-profile");
            psi.ArgumentList.Add("--disable-build-servers");
        }
        else
        {
            var scriptPath = Path.Combine(execDir, "script.py");
            await File.WriteAllTextAsync(scriptPath, code, Encoding.UTF8, ct);
            psi = PipelineHostProcess.Create("python", lease.WorkingDirectoryPath);
            psi.ArgumentList.Add("-I");
            psi.ArgumentList.Add("-u");
            psi.ArgumentList.Add(scriptPath);
        }

        psi.Environment["PUDDING_RUN_ID"] = run.RunId;
        psi.Environment["PUDDING_NODE_ID"] = nodeSpec.NodeId;
        psi.Environment["PUDDING_UPSTREAM_FILE"] = inputFile;
        psi.Environment["PUDDING_WORKDIR"] = lease.WorkingDirectoryPath;

        try
        {
            var result = await PipelineHostProcess.RunAsync(psi, TimeSpan.FromSeconds(timeoutSec), ct);
            var stdout = result.Stdout.Text;
            var stderr = result.Stderr.Text;
            var md = $"**代码执行（{lang}，exit={result.ExitCode}）**\n" +
                (string.IsNullOrWhiteSpace(stdout) ? "" : $"\n```text\n{Truncate(stdout, 3000)}\n```") +
                (string.IsNullOrWhiteSpace(stderr) ? "" : $"\n**stderr:**\n```text\n{Truncate(stderr, 1500)}\n```");
            return (result.ExitCode == 0, md, JsonSerializer.Serialize(new
            {
                exitCode = result.ExitCode, stdout, stderr, durationMs = timer.ElapsedMilliseconds,
                stdoutTruncated = result.Stdout.Truncated, stderrTruncated = result.Stderr.Truncated,
                parsedJson = result.Stdout.Truncated ? null : TryParseJson(stdout)
            }));
        }
        catch (TimeoutException)
        {
            return (false, $"代码执行超过 {timeoutSec} 秒，已超时。", null);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return (false, $"**代码执行异常（{lang}）**：{ex.Message}", null);
        }
    }

    private static async Task<(bool Succeeded, string OutputMarkdown, string? OutputJson)> ExecuteHttpComponentAsync(
        TaskPipelineRunRecord run,
        PipelineNodeSpec nodeSpec,
        IReadOnlyList<TaskPipelineHandoffRecord> upstream,
        CancellationToken ct)
    {
        var timer = Stopwatch.StartNew();
        var cfg = nodeSpec.Config;
        if (!cfg.TryGetValue("url", out var url) || string.IsNullOrWhiteSpace(url)
            || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return (false, "WEB 请求组件缺少合法的 http/https `url` 配置。", null);
        }

        var methodName = cfg.TryGetValue("method", out var m) && !string.IsNullOrWhiteSpace(m) ? m.Trim().ToUpperInvariant() : "GET";
        var timeoutSec = cfg.TryGetValue("timeoutSeconds", out var ts) && int.TryParse(ts, out var s) ? Math.Clamp(s, 2, 120) : 30;
        var upstreamText = BuildOperatorInputText(run, upstream);

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(timeoutSec) };
        using var req = new HttpRequestMessage(new HttpMethod(methodName), uri);

        if (cfg.TryGetValue("headersJson", out var hj) && !string.IsNullOrWhiteSpace(hj))
        {
            try
            {
                var headers = JsonSerializer.Deserialize<Dictionary<string, string>>(hj);
                if (headers is not null)
                {
                    foreach (var (hk, hv) in headers)
                        req.Headers.TryAddWithoutValidation(hk, hv);
                }
            }
            catch { /* 忽略非法 header JSON */ }
        }

        if (methodName is "POST" or "PUT" or "PATCH" && cfg.TryGetValue("bodyTemplate", out var bt) && !string.IsNullOrWhiteSpace(bt))
        {
            var body = PipelineTemplateRenderer.Render(bt, ExpressionContext(run, nodeSpec.NodeId, upstreamText));
            req.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        try
        {
            using var resp = await http.SendAsync(req, ct);
            var respBody = await resp.Content.ReadAsStringAsync(ct);
            var ok = resp.IsSuccessStatusCode;
            var md = $"**WEB 请求**：`{methodName} {uri}` → HTTP `{(int)resp.StatusCode} {resp.ReasonPhrase}`\n" +
                (string.IsNullOrWhiteSpace(respBody) ? "" : $"\n```json\n{Truncate(respBody, 2500)}\n```");
            return (ok, md, JsonSerializer.Serialize(new { statusCode = (int)resp.StatusCode, body = respBody, parsedJson = TryParseJson(respBody), durationMs = timer.ElapsedMilliseconds }));
        }
        catch (Exception ex)
        {
            return (false, $"**WEB 请求异常**（`{methodName} {uri}`）：{ex.Message}", null);
        }
    }

    private const string CollectIssueNodeId = "collect-issue";

    private static bool IsIssueIntake(PipelineNodeSpec node) => node.NodeId == CollectIssueNodeId
        && string.Equals(node.Kind, PipelineNodeKinds.Tool, StringComparison.OrdinalIgnoreCase)
        && string.Equals(node.ComponentType, "builtin.task.intake", StringComparison.OrdinalIgnoreCase);

    private static bool IsTaskCreated(PipelineTriggerSourceKind kind, string adapter, string eventType) =>
        kind == PipelineTriggerSourceKind.InternalDomain && adapter == "task_ledger"
        && string.Equals(eventType, "task.created", StringComparison.OrdinalIgnoreCase);

    // 只投影当前启动事务已经核对过工作区和执行归属的任务字段，不扩大通用事件的可见范围。
    private static readonly Dictionary<string, Func<WorkspaceTaskEntity, string?>> IssueFields = new()
    {
        ["taskId"] = t => t.TaskId,
        ["title"] = t => t.Title,
        ["description"] = t => t.Description,
        ["acceptanceCriteria"] = t => t.AcceptanceCriteria
    };

    private static PipelineGraphDocument WithIssueInputMappings(PipelineGraphDocument graph)
    {
        bool NeedsMapping(PipelineTriggerSpec trigger) =>
            IsTaskCreated(trigger.SourceKind, trigger.SourceAdapter, trigger.EventType)
            && IssueFields.Keys.Any(key => trigger.InputMappings?.GetValueOrDefault(key) != "$.task." + key);

        if (!graph.Triggers.Any(NeedsMapping)) return graph;
        return graph with
        {
            Triggers = graph.Triggers.Select(trigger =>
            {
                if (!NeedsMapping(trigger)) return trigger;
                var mappings = trigger.InputMappings?.ToDictionary() ?? new Dictionary<string, string>();
                foreach (var key in IssueFields.Keys) mappings[key] = "$.task." + key;
                return trigger with { InputMappings = mappings };
            }).ToArray()
        };
    }

    private static string MapIssueInput(string? payloadJson, WorkspaceTaskEntity? task)
    {
        var input = TryParseJson(payloadJson) is { ValueKind: JsonValueKind.Object } payload
            ? JsonObject.Create(payload)! : new JsonObject();
        foreach (var (key, read) in IssueFields)
            input[key] = task == null ? null : read(task);
        input.Remove("initialPrompt");
        return input.ToJsonString(ReadableJsonOptions);
    }

    private static string? BuildInitialInputPayloadJson(
        string? rawInputPayloadJson,
        string title,
        string? taskId,
        string? initialPrompt)
    {
        var hasRaw = !string.IsNullOrWhiteSpace(rawInputPayloadJson);
        var hasPrompt = !string.IsNullOrWhiteSpace(initialPrompt);
        if (!hasRaw && !hasPrompt)
            return null;

        if (hasRaw)
        {
            var trimmed = rawInputPayloadJson!.Trim();
            if (!hasPrompt)
                return trimmed;

            try
            {
                if (JsonNode.Parse(trimmed) is JsonObject obj)
                {
                    if (!obj.ContainsKey("initialPrompt") || string.IsNullOrWhiteSpace(obj["initialPrompt"]?.ToString()))
                        obj["initialPrompt"] = initialPrompt!.Trim();
                    if (!obj.ContainsKey("title") && !string.IsNullOrWhiteSpace(title))
                        obj["title"] = title;
                    if (!obj.ContainsKey("taskId") && !string.IsNullOrWhiteSpace(taskId))
                        obj["taskId"] = taskId;
                    return obj.ToJsonString(ReadableJsonOptions);
                }
            }
            catch
            {
                // 非对象 JSON 保留原始载荷
            }

            return trimmed;
        }

        var synthesized = new JsonObject
        {
            ["title"] = title,
            ["initialPrompt"] = initialPrompt!.Trim()
        };
        if (!string.IsNullOrWhiteSpace(taskId))
            synthesized["taskId"] = taskId;
        return synthesized.ToJsonString(ReadableJsonOptions);
    }

    private static (string Json, string SummaryMarkdown) BuildIntakeDocument(
        TaskPipelineRunRecord run,
        TaskPipelineNodeRunRecord nodeRun)
    {
        var intakeObj = new JsonObject();

        if (!string.IsNullOrWhiteSpace(run.InputPayloadJson))
        {
            var raw = run.InputPayloadJson.Trim();
            try
            {
                var parsed = JsonNode.Parse(raw);
                if (parsed is JsonObject parsedObj)
                {
                    foreach (var kv in parsedObj)
                        intakeObj[kv.Key] = kv.Value?.DeepClone();
                }
                else if (parsed is not null)
                {
                    intakeObj["payload"] = parsed;
                }
            }
            catch
            {
                intakeObj["rawPayload"] = raw;
            }
        }

        var nodeUserPrompt = string.Join(
            "\n\n",
            nodeRun.Messages
                .Where(m => string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(m.Role, "steering", StringComparison.OrdinalIgnoreCase))
                .Select(m => m.Content.Trim())
                .Where(c => c.Length > 0));

        if (!intakeObj.ContainsKey("runId"))
            intakeObj["runId"] = run.RunId;
        if (!intakeObj.ContainsKey("workspaceId"))
            intakeObj["workspaceId"] = run.WorkspaceId;
        if ((!intakeObj.ContainsKey("title") || string.IsNullOrWhiteSpace(intakeObj["title"]?.ToString()))
            && !string.IsNullOrWhiteSpace(run.Title))
            intakeObj["title"] = run.Title;
        if (!intakeObj.ContainsKey("taskId") && !string.IsNullOrWhiteSpace(run.TaskId))
            intakeObj["taskId"] = run.TaskId;
        if ((!intakeObj.ContainsKey("initialPrompt") || string.IsNullOrWhiteSpace(intakeObj["initialPrompt"]?.ToString()))
            && !string.IsNullOrWhiteSpace(nodeUserPrompt))
            intakeObj["initialPrompt"] = nodeUserPrompt;
        if (!intakeObj.ContainsKey("collectedAtUtc"))
            intakeObj["collectedAtUtc"] = DateTimeOffset.UtcNow.ToString("O");

        string? Text(string key) => intakeObj[key] is JsonValue value && value.TryGetValue<string>(out var text)
            && !string.IsNullOrWhiteSpace(text) ? text : null;

        var promptPreview = intakeObj["initialPrompt"]?.ToString()
            ?? intakeObj["description"]?.ToString()
            ?? intakeObj["issue"]?.ToString();
        if (nodeRun.NodeId == CollectIssueNodeId)
        {
            // 触发器自动生成的提示只描述事件，不能替代正文。手动启动仍允许直接输入需求。
            promptPreview = Text("description") ?? (run.TriggerEventId == null ? Text("issue") ?? nodeUserPrompt : null);
            if (string.IsNullOrWhiteSpace(promptPreview))
                throw new InvalidOperationException("缺少任务正文，已停止自动修复。请补充问题描述和复现步骤后重新发起流水线。");
        }

        var json = intakeObj.ToJsonString(ReadableJsonOptions);
        var byteCount = Encoding.UTF8.GetByteCount(json);

        var sb = new StringBuilder();
        sb.AppendLine($"已完成上游输入收集并写入隔离目录 `intake.json`（{byteCount} 字节）。");
        if (!string.IsNullOrWhiteSpace(run.Title))
            sb.AppendLine($"- 任务标题：{run.Title}");
        if (!string.IsNullOrWhiteSpace(promptPreview))
        {
            sb.AppendLine("- 初始需求/输入摘要：");
            sb.AppendLine(Truncate(promptPreview.Trim(), 2000));
        }
        if (nodeRun.NodeId == CollectIssueNodeId && Text("acceptanceCriteria") is { } criteria)
        {
            sb.AppendLine("- 验收标准：");
            sb.AppendLine(Truncate(criteria.Trim(), 1500));
        }

        return (json, sb.ToString().Trim());
    }

    private static string? ExtractEntryNodeUserPrompt(TaskPipelineRunRecord run)
    {
        if (run.Definition is null || run.Nodes.Count == 0)
            return null;

        var nodesWithForwardIncoming = run.Definition.Edges
            .Where(e => PipelineEdgeOutcomes.IsForwardCompletionOutcome(e.Outcome))
            .Select(e => e.ToNodeId)
            .ToHashSet(StringComparer.Ordinal);

        var prompts = run.Nodes
            .Where(n => !nodesWithForwardIncoming.Contains(n.NodeId))
            .SelectMany(n => n.Messages)
            .Where(m => string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase))
            .Select(m => m.Content.Trim())
            .Where(c => c.Length > 0)
            .ToArray();

        return prompts.Length == 0 ? null : string.Join("\n\n", prompts);
    }

    private static string? TryResolveExplicitRepositoryRoot(TaskPipelineRunRecord run, PipelineGraphDocument def)
    {
        if (!string.IsNullOrWhiteSpace(run.InputPayloadJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(run.InputPayloadJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var key in new[] { "repositoryPath", "repoPath", "projectRoot" })
                    {
                        if (doc.RootElement.TryGetProperty(key, out var prop)
                            && prop.ValueKind == JsonValueKind.String)
                        {
                            var candidate = prop.GetString()?.Trim();
                            if (!string.IsNullOrWhiteSpace(candidate) && Directory.Exists(candidate))
                                return Path.GetFullPath(candidate);
                        }
                    }
                }
            }
            catch
            {
                // 忽略非 JSON 或无效路径
            }
        }

        foreach (var key in new[] { "repositoryPath", "repoPath", "projectRoot" })
        {
            if (def.Metadata.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val))
            {
                var candidate = val.Trim();
                if (Directory.Exists(candidate))
                    return Path.GetFullPath(candidate);
            }
        }

        return null;
    }

    private static readonly JsonSerializerOptions ReadableJsonOptions = new(PipelineDslJson.Options)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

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
