using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using PuddingCode.Models;
using PuddingCode.Pipelines;
using PuddingCode.Tools;
using PuddingPipelineDsl;
using PuddingPipelinePolicy.Contracts;

namespace PuddingRuntime.Services.Pipelines;

public sealed class ManagePipelineArgs
{
    [JsonPropertyName("action")]
    [Description("操作类型：list_definitions | save_dsl | seed_template | list_runs | list_runs_summary | inspect_run | start_run | step_run | pause | resume | cancel | rollback | update_node_gate | approve_node | reject_node | edit_handoff | message_node_agent | list_triggers | dispatch_event")]
    public string Action { get; set; } = string.Empty;

    [JsonPropertyName("graph_id")]
    [Description("工作流定义 ID")]
    public string? GraphId { get; set; }

    [JsonPropertyName("run_id")]
    [Description("流水线运行实例 ID")]
    public string? RunId { get; set; }

    [JsonPropertyName("request_id")]
    [Description("start_run 启动请求编号。同一调用者重试时沿用原编号。")]
    public string? RequestId { get; set; }

    [JsonPropertyName("expected_task_version")]
    public int? ExpectedTaskVersion { get; set; }

    [JsonPropertyName("task_id")]
    [Description("关联的任务 ID（可选）")]
    public string? TaskId { get; set; }

    [JsonPropertyName("node_id")]
    [Description("目标节点 ID")]
    public string? NodeId { get; set; }

    [JsonPropertyName("title")]
    [Description("流水线运行标题（可选）")]
    public string? Title { get; set; }

    [JsonPropertyName("source")]
    [Description("JSON IR v3 或声明式 JS 工作流定义源码（save_dsl 时必填）")]
    public string? Source { get; set; }

    [JsonPropertyName("language")]
    [Description("DSL 语言：auto | json | js")]
    public string? Language { get; set; }

    [JsonPropertyName("expected_revision")]
    [Description("预期当前修订号（CAS）")]
    public int? ExpectedRevision { get; set; }

    [JsonPropertyName("limit")]
    [Description("list_runs / list_runs_summary 的返回条数上限（1–200，默认 50）")]
    public int? Limit { get; set; }

    [JsonPropertyName("offset")]
    [Description("list_runs / list_runs_summary 的分页偏移（0 起，默认 0；与 total 比较可翻页）")]
    public int? Offset { get; set; }

    [JsonPropertyName("approval_gate_mode")]
    [Description("节点审批模式：Auto | ApproveBeforeStart | ApproveBeforeHandoff | ApproveBoth")]
    public string? ApprovalGateMode { get; set; }

    [JsonPropertyName("message")]
    [Description("发给节点子代理的消息、审批备注、打回原因或下游交接上下文")]
    public string? Message { get; set; }

    [JsonPropertyName("context_mode")]
    [Description("交接包上下文模式：append | replace")]
    public string? ContextMode { get; set; }

    [JsonPropertyName("comment")]
    [Description("交接包修改评论")]
    public string? Comment { get; set; }

    [JsonPropertyName("resume_if_waiting")]
    [Description("向节点子代理发消息后是否自动恢复推进（默认 true）")]
    public bool? ResumeIfWaiting { get; set; }

    [JsonPropertyName("event_type")]
    [Description("dispatch_event 时的事件类型（例如 task.created / external.github.issue.opened）")]
    public string? EventType { get; set; }

    [JsonPropertyName("payload_json")]
    [Description("初始输入载荷或触发事件载荷 JSON")]
    public string? PayloadJson { get; set; }

    [JsonPropertyName("default_node_route_key")]
    [Description("start_run 时显式指定的执行节点默认模型路由（格式 provider/model，或 inherit_workspace_default）")]
    public string? DefaultNodeRouteKey { get; set; }

    [JsonPropertyName("default_checker_route_key")]
    [Description("start_run 时显式指定的检查器/判定器默认模型路由（格式 provider/model，或 inherit_workspace_default）")]
    public string? DefaultCheckerRouteKey { get; set; }
}

/// <summary>
/// 主代理任务流水线控制面工具（ADR-100 D9）：
/// 允许主代理查询流水线与节点状态、暂停/恢复/撤回、新建或修订 JSON/JS 工作流、
/// 调整节点自动/审批门控、编辑交接包上下文及向独立节点子代理发送消息干预。
/// </summary>
[Tool(
    id: "manage_pipeline",
    name: "管理工作流与任务流水线 (workflow)",
    description: "管理工作区任务流水线与工作流图（查询、新建/修改 JSON 或 JS 声明式工作流、启动、暂停/恢复、撤回回滚、设置节点自动/审批模式、批准/打回节点、编辑交付上下文 Handoff、向指定节点子代理发消息干预、触发领域事件）。",
    category: ToolCategory.Orchestration,
    permission: ToolPermissionLevel.High,
    CatalogPath = "任务与工作流/编排", ShortDescription = "管理工作流与流水线")]
public sealed class ManagePipelineTool(ITaskPipelineService pipelines) : PuddingToolBase<ManagePipelineArgs>
{
    protected override async Task<ToolExecutionResult> ExecuteCoreAsync(
        ManagePipelineArgs args,
        ToolExecutionContext context,
        CancellationToken ct)
    {
        var action = (args.Action ?? string.Empty).Trim().ToLowerInvariant();
        var workspaceId = context.WorkspaceId;
        var actor = $"agent:{context.AgentInstanceId}";

        try
        {
            if (context.DelegationDepth > 0)
                return ToolExecutionResult.Fail("请由主智能体管理工作流。");

            // Service operations on a running workflow take an id rather than
            // a workspace. Resolve it in the caller's scope before any mutation.
            TaskPipelineRunRecord? run = null;
            if (action is "inspect_run" or "step_run" or "pause" or "resume" or "cancel"
                or "rollback" or "update_node_gate" or "approve_node" or "reject_node"
                or "edit_handoff" or "message_node_agent")
            {
                run = await pipelines.GetRunAsync(Require(args.RunId, "run_id"), ct);
                if (run is null || !string.Equals(run.WorkspaceId, workspaceId, StringComparison.Ordinal))
                    return ToolExecutionResult.Fail("当前工作区找不到这次运行，请用 list_runs 查询。");
            }

            object payload = action switch
            {
                "list_definitions" => await pipelines.ListDefinitionsAsync(workspaceId, ct),
                "seed_template" => await pipelines.SeedIssueToCommitTemplateAsync(workspaceId, actor, ct),
                "save_dsl" => await pipelines.SaveDefinitionFromDslAsync(new SavePipelineDslRequest
                {
                    WorkspaceId = workspaceId,
                    Source = Require(args.Source, "source"),
                    Language = args.Language ?? "auto",
                    ExpectedCurrentRevision = args.ExpectedRevision,
                    Actor = actor
                }, ct),
                "list_runs" => FilterByGraph((await pipelines.ListRunsPageAsync(
                    workspaceId, args.TaskId, args.Limit ?? 50, args.Offset ?? 0, ct)).Items, args.GraphId),
                "list_runs_summary" => await SummarizeRunsAsync(pipelines, workspaceId, args, ct),
                "inspect_run" => run!,
                "start_run" => await pipelines.StartRunAsync(new StartPipelineRunRequest
                {
                    WorkspaceId = workspaceId,
                    GraphId = Require(args.GraphId, "graph_id"),
                    TaskId = args.TaskId,
                    RequestId = args.RequestId,
                    ExpectedTaskVersion = args.ExpectedTaskVersion,
                    RootSessionId = context.SessionId,
                    Title = args.Title,
                    InputPayloadJson = args.PayloadJson,
                    InitialPrompt = args.Message,
                    DefaultNodeRouteKey = args.DefaultNodeRouteKey,
                    DefaultCheckerRouteKey = args.DefaultCheckerRouteKey,
                    Actor = actor
                }, ct),
                "step_run" => await StepAndReturnAsync(Require(args.RunId, "run_id"), ct),
                "pause" => await pipelines.PauseRunAsync(Require(args.RunId, "run_id"), actor, ct),
                "resume" => await pipelines.ResumeRunAsync(Require(args.RunId, "run_id"), actor, ct),
                "cancel" => await pipelines.CancelRunAsync(Require(args.RunId, "run_id"), actor, ct),
                "rollback" => await pipelines.RollbackRunToNodeAsync(
                    Require(args.RunId, "run_id"),
                    Require(args.NodeId, "node_id"),
                    args.Message,
                    actor,
                    ct),
                "update_node_gate" => await pipelines.UpdateNodeApprovalGateAsync(
                    Require(args.RunId, "run_id"),
                    Require(args.NodeId, "node_id"),
                    ParseGateMode(Require(args.ApprovalGateMode, "approval_gate_mode")),
                    actor,
                    ct),
                "approve_node" => await pipelines.ApproveNodeAsync(
                    Require(args.RunId, "run_id"),
                    Require(args.NodeId, "node_id"),
                    args.Comment,
                    args.Message,
                    actor,
                    ct),
                "reject_node" => await pipelines.RejectNodeAsync(
                    Require(args.RunId, "run_id"),
                    Require(args.NodeId, "node_id"),
                    Require(args.Message, "message"),
                    actor,
                    ct),
                "edit_handoff" => await pipelines.EditHandoffAsync(new EditPipelineHandoffRequest
                {
                    RunId = Require(args.RunId, "run_id"),
                    FromNodeId = Require(args.NodeId, "node_id"),
                    ExpectedVersion = args.ExpectedRevision,
                    DownstreamContextMode = args.ContextMode ?? "append",
                    DownstreamMessageMarkdown = args.Message ?? string.Empty,
                    Comment = args.Comment,
                    Actor = actor
                }, ct),
                "message_node_agent" => await pipelines.SendMessageToNodeAgentAsync(
                    Require(args.RunId, "run_id"),
                    Require(args.NodeId, "node_id"),
                    Require(args.Message, "message"),
                    args.ResumeIfWaiting ?? true,
                    actor,
                    role: "steering",
                    ct),
                "list_triggers" => FilterByGraph(await pipelines.ListTriggersAsync(workspaceId, ct), args.GraphId),
                "dispatch_event" => await pipelines.DispatchTriggerEventAsync(new PipelineTriggerEventEnvelope
                {
                    SourceKind = PipelineTriggerSourceKind.ExplicitCommand,
                    SourceAdapter = "main_agent_tool",
                    EventType = Require(args.EventType, "event_type"),
                    WorkspaceId = workspaceId,
                    IdempotencyKey = $"agent:{context.AgentInstanceId}:{args.EventType}:{Guid.NewGuid():N}",
                    ActorKind = "main_agent",
                    ActorId = context.AgentInstanceId,
                    TaskId = args.TaskId,
                    PayloadJson = args.PayloadJson
                }, ct),
                _ => throw new ArgumentException($"未知的 action '{args.Action}'。")
            };

            return ToolExecutionResult.Ok(JsonSerializer.Serialize(payload, PipelineDslJson.Options));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ToolExecutionResult.Fail(JsonSerializer.Serialize(new { error = ex.Message }));
        }
    }

    private async Task<TaskPipelineRunRecord> StepAndReturnAsync(string runId, CancellationToken ct)
    {
        await pipelines.ExecuteNextReadyNodeAsync(runId, ct);
        return await pipelines.GetRunAsync(runId, ct)
            ?? throw new KeyNotFoundException($"Run '{runId}' not found.");
    }

    /// <summary>
    /// 查询类动作与变更类动作共用同一个参数包，<c>graph_id</c> 对它们同样是过滤条件。
    /// 过滤放在工具边界而不是服务契约上：<see cref="ITaskPipelineService"/> 有多个实现与测试替身，
    /// 为一个只影响展示面的过滤条件扩接口签名，会把这个变更扩散到无关实现。
    /// 未提供 <c>graph_id</c> 时保持原有「返回工作区全量」的行为。
    /// </summary>
    private static IReadOnlyList<TaskPipelineRunRecord> FilterByGraph(
        IReadOnlyList<TaskPipelineRunRecord> runs,
        string? graphId)
        => string.IsNullOrWhiteSpace(graphId)
            ? runs
            : runs.Where(r => string.Equals(r.GraphId, graphId.Trim(), StringComparison.Ordinal)).ToList();

    /// <summary>
    /// <c>list_runs</c> 回完整运行记录（内嵌 definition / nodes / edgeDecisions），实测 11 条即 766,876 字符、
    /// 满载 50 条约 350 万字符，单次调用足以压垮上下文。本动作只回标量字段与节点/边计数。
    /// </summary>
    /// <remarks>
    /// 分页与总数来自 <see cref="ITaskPipelineService.ListRunsPageAsync"/>：<c>total</c> 是同过滤条件的总条数，
    /// <c>truncated</c> 严格等于「本页之后还有更早的运行」（<c>offset + scanned &lt; total</c>）。
    /// <c>scanned</c> / <c>truncated</c> 必须用**过滤前**的条数 —— 用过滤后的条数会把
    /// 「本页还有更早的运行、但被 graph_id 筛掉」误报成到底了。
    /// </remarks>
    private static async Task<object> SummarizeRunsAsync(
        ITaskPipelineService pipelines,
        string workspaceId,
        ManagePipelineArgs args,
        CancellationToken ct)
    {
        var limit = Math.Clamp(args.Limit ?? 50, 1, 200);
        var offset = Math.Max(0, args.Offset ?? 0);
        var page = await pipelines.ListRunsPageAsync(workspaceId, args.TaskId, limit, offset, ct);
        var runs = FilterByGraph(page.Items, args.GraphId);

        return new
        {
            limit = page.Limit,
            offset = page.Offset,
            total = page.Total,
            returned = runs.Count,
            scanned = page.Items.Count,
            truncated = page.HasMore,
            items = runs.Select(r => new
            {
                r.RunId,
                r.GraphId,
                r.TaskId,
                r.Title,
                status = r.Status.ToString(),
                r.CreatedAtUtc,
                r.UpdatedAtUtc,
                r.CompletedAtUtc,
                nodeCount = r.Nodes.Count,
                edgeCount = r.EdgeDecisions.Count,
            }).ToList(),
        };
    }

    private static IReadOnlyList<TaskPipelineTriggerRecord> FilterByGraph(
        IReadOnlyList<TaskPipelineTriggerRecord> triggers,
        string? graphId)
        => string.IsNullOrWhiteSpace(graphId)
            ? triggers
            : triggers.Where(t => string.Equals(t.GraphId, graphId.Trim(), StringComparison.Ordinal)).ToList();

    private static string Require(string? value, string name)
        => string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException($"缺少必填参数 '{name}'。")
            : value.Trim();

    private static PipelineApprovalGateMode ParseGateMode(string raw)
        => Enum.TryParse<PipelineApprovalGateMode>(raw, ignoreCase: true, out var mode) && Enum.IsDefined(mode)
            ? mode
            : throw new ArgumentException($"无效的 approval_gate_mode '{raw}'。");
}
