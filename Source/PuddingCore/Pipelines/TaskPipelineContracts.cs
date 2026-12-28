using PuddingCode.Runtime;
using PuddingPipelineDsl;
using PuddingPipelinePolicy.Contracts;
using PuddingWorkspaceIsolation.Contracts;

namespace PuddingCode.Pipelines;

public enum TaskPipelineRunStatus
{
    Active = 0,
    Paused = 1,
    AwaitingApproval = 2,
    AwaitingHumanInput = 3,
    Completed = 4,
    Failed = 5,
    Cancelled = 6
}

public static class TaskPipelineEventTypes
{
    public const string RunCreated = "pipeline.run.created";
    public const string RunPaused = "pipeline.run.paused";
    public const string RunResumed = "pipeline.run.resumed";
    public const string RunRolledBack = "pipeline.run.rolled_back";
    public const string RunCompleted = "pipeline.run.completed";
    public const string RunFailed = "pipeline.run.failed";
    public const string RunCancelled = "pipeline.run.cancelled";
    public const string NodeReady = "pipeline.node.ready";
    public const string NodeStarted = "pipeline.node.started";
    public const string NodeAwaitingStartApproval = "pipeline.node.awaiting_start_approval";
    public const string NodeAwaitingHumanInput = "pipeline.node.awaiting_human_input";
    public const string NodeAwaitingHandoffApproval = "pipeline.node.awaiting_handoff_approval";
    public const string NodeDeferred = "pipeline.node.deferred";
    public const string NodeCompleted = "pipeline.node.completed";
    public const string NodeFailed = "pipeline.node.failed";
    public const string NodeHumanIntervened = "pipeline.node.human_intervened";
    public const string VerificationCompleted = "pipeline.verification.decided";
    public const string HandoffDrafted = "pipeline.handoff.drafted";
    public const string HandoffRevised = "pipeline.handoff.revised";
    public const string HandoffCommitted = "pipeline.handoff.committed";
    public const string ApprovalGranted = "pipeline.approval.granted";
    public const string ApprovalRejected = "pipeline.approval.rejected";
    public const string IsolationLeased = "pipeline.isolation.leased";
    public const string TriggerDispatched = "pipeline.trigger.dispatched";
    public const string HookExecuted = "pipeline.hook.executed";
    public const string CustomEventEmitted = "pipeline.custom_event.emitted";
    public const string OutcomeRouted = "pipeline.outcome.routed";
    public const string EscalatedToMainAgent = "pipeline.node.escalated_main_agent";
}

public sealed record TaskPipelineDefinitionRecord
{
    public required string GraphId { get; init; }
    public required string WorkspaceId { get; init; }
    public required string Title { get; init; }
    public string Objective { get; init; } = string.Empty;
    public int CurrentRevision { get; init; }
    public required string RevisionId { get; init; }
    public required string DefinitionJson { get; init; }
    public string? DefinitionYaml { get; init; }
    public required PipelineGraphDocument Document { get; init; }
    public string CreatedBy { get; init; } = "system";
    public DateTimeOffset CreatedAtUtc { get; init; }
    public DateTimeOffset UpdatedAtUtc { get; init; }
}

public sealed record TaskPipelineNodeMessageRecord
{
    public required string MessageId { get; init; }
    public required string RunId { get; init; }
    public required string NodeId { get; init; }
    /// <summary>user | assistant | system | checker | steering</summary>
    public required string Role { get; init; }
    public string AuthorId { get; init; } = string.Empty;
    public required string Content { get; init; }
    public string? Reasoning { get; init; }
    public string? ToolCallsJson { get; init; }
    public DateTimeOffset CreatedAtUtc { get; init; }
}

public sealed record TaskPipelineVerificationRecord
{
    public required string VerificationId { get; init; }
    public required string RunId { get; init; }
    public required string NodeId { get; init; }
    public int LoopIndex { get; init; }
    public IReadOnlyList<PipelineL1CheckResult> L1Results { get; init; } = Array.Empty<PipelineL1CheckResult>();
    public PipelineVerificationDecision FinalDecision { get; init; }
    public PipelineNodeLifecycleStatus NextNodeStatus { get; init; }
    public string ReasonCode { get; init; } = string.Empty;
    public string Summary { get; init; } = string.Empty;
    public string? FeedbackToSubAgent { get; init; }
    public string? QuestionForHuman { get; init; }
    public bool WasDowngraded { get; init; }
    public DateTimeOffset CreatedAtUtc { get; init; }
}

public sealed record TaskPipelineHandoffRevisionRecord
{
    public required string HandoffId { get; init; }
    public int Version { get; init; }
    public string EditedBy { get; init; } = string.Empty;
    public string DownstreamContextMode { get; init; } = "append";
    public string MessageMarkdown { get; init; } = string.Empty;
    public string? Comment { get; init; }
    public DateTimeOffset CreatedAtUtc { get; init; }
}

public sealed record TaskPipelineHandoffRecord
{
    public string? FiredPort { get; init; }
    public string? OutputJson { get; init; }
    public required string HandoffId { get; init; }
    public required string RunId { get; init; }
    public required string FromNodeId { get; init; }
    public IReadOnlyList<string> ToNodeIds { get; init; } = Array.Empty<string>();
    public int Version { get; init; } = 1;
    /// <summary>draft | awaiting_approval | committed | superseded</summary>
    public string Status { get; init; } = "draft";
    public string SummaryMarkdown { get; init; } = string.Empty;
    public string? GitBranchName { get; init; }
    public string? BaseCommitSha { get; init; }
    public string? HeadCommitSha { get; init; }
    public IReadOnlyList<string> ChangedFiles { get; init; } = Array.Empty<string>();
    public string DiffSummary { get; init; } = string.Empty;
    public bool L1Passed { get; init; }
    public PipelineVerificationDecision L2Decision { get; init; }
    public int LoopCount { get; init; }
    public string DownstreamContextMode { get; init; } = "append";
    public string DownstreamMessageMarkdown { get; init; } = string.Empty;
    public string? EditedBy { get; init; }
    public DateTimeOffset UpdatedAtUtc { get; init; }
    public IReadOnlyList<TaskPipelineHandoffRevisionRecord> Revisions { get; init; } = Array.Empty<TaskPipelineHandoffRevisionRecord>();
}

public sealed record TaskPipelineNodeRunRecord
{
    public required string RunId { get; init; }
    public required string NodeId { get; init; }
    public required string Title { get; init; }
    public string Kind { get; init; } = "subAgent";
    public PipelineNodeLifecycleStatus Status { get; init; }
    public PipelineApprovalGateMode ApprovalGateMode { get; init; }
    public int Attempt { get; init; } = 1;
    public int VerificationLoopCount { get; init; }
    public int ConsecutiveNoProgressCount { get; init; }
    public string? LastEvidenceFingerprint { get; init; }
    public string? SubSessionId { get; init; }
    public string? LeaseId { get; init; }
    public WorkspaceIsolationMode? EffectiveIsolationMode { get; init; }
    public string? WorkingDirectoryPath { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public string? GitRepositoryRoot { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public string? SharedFromLeaseId { get; init; }
    public string? GitBranchName { get; init; }
    public string? BaseCommitSha { get; init; }
    public string? HeadCommitSha { get; init; }
    public string? FiredPort { get; init; }
    public string? OutputJson { get; init; }
    public string? ActualSubSessionId { get; init; }
    public string? ActiveSubAgentRunId { get; init; }
    public DateTimeOffset? StartedAtUtc { get; init; }
    public DateTimeOffset? FinishedAtUtc { get; init; }
    public string? LastReply { get; init; }
    public string? LastQuestionForHuman { get; init; }
    public PipelineVerificationDecision? LastVerificationDecision { get; init; }
    public string? LastVerificationReason { get; init; }
    public string? LastVerificationSummary { get; init; }
    public DateTimeOffset? NextEligibleAtUtc { get; init; }
    public DateTimeOffset UpdatedAtUtc { get; init; }
    public IReadOnlyList<TaskPipelineNodeMessageRecord> Messages { get; init; } = Array.Empty<TaskPipelineNodeMessageRecord>();
    public IReadOnlyList<TaskPipelineVerificationRecord> Verifications { get; init; } = Array.Empty<TaskPipelineVerificationRecord>();
}

public sealed record TaskPipelineEventRecord
{
    public required string EventId { get; init; }
    public required string RunId { get; init; }
    public long Sequence { get; init; }
    public required string EventType { get; init; }
    public string? NodeId { get; init; }
    public string Actor { get; init; } = "system";
    public string Summary { get; init; } = string.Empty;
    public DateTimeOffset OccurredAtUtc { get; init; }
}

public sealed record TaskPipelineEdgeRunRecord(string EdgeId, string FromNodeId, int Attempt, string Decision);

public sealed record TaskPipelineRunRecord
{
    public int TriggerDepth { get; init; }
    public string? CorrelationId { get; init; }
    public required string RunId { get; init; }
    public required string GraphId { get; init; }
    public required string RevisionId { get; init; }
    public required string WorkspaceId { get; init; }
    public string? TaskId { get; init; }
    public string RootSessionId { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public TaskPipelineRunStatus Status { get; init; }
    public string CreatedBy { get; init; } = "system";
    public string? TriggerEventId { get; init; }
    public string? InputPayloadJson { get; init; }
    /// <summary>启动该次运行实例时显式指定的执行节点默认模型路由（覆盖模板全局默认，低于节点级显式配置）。</summary>
    public string? DefaultNodeRouteKey { get; init; }
    /// <summary>启动该次运行实例时显式指定的检查器/判定器默认模型路由。</summary>
    public string? DefaultCheckerRouteKey { get; init; }
    public DateTimeOffset CreatedAtUtc { get; init; }
    public DateTimeOffset UpdatedAtUtc { get; init; }
    public DateTimeOffset? CompletedAtUtc { get; init; }
    public PipelineGraphDocument? Definition { get; init; }
    public IReadOnlyList<TaskPipelineEdgeRunRecord> EdgeDecisions { get; init; } = [];
    public IReadOnlyList<TaskPipelineNodeRunRecord> Nodes { get; init; } = Array.Empty<TaskPipelineNodeRunRecord>();
    public IReadOnlyList<TaskPipelineHandoffRecord> Handoffs { get; init; } = Array.Empty<TaskPipelineHandoffRecord>();
    public IReadOnlyList<TaskPipelineEventRecord> Events { get; init; } = Array.Empty<TaskPipelineEventRecord>();
}

/// <summary>
/// 运行列表的分页结果。<see cref="Total"/> 是与 <c>taskId</c> / <c>rootSessionId</c> 同口径的总条数，
/// 不受 <see cref="Limit"/> / <see cref="Offset"/> 影响；调用方据此判断是否还有下一页，
/// 不再靠「返回条数 == limit」猜测。
/// </summary>
public sealed record TaskPipelineRunPage
{
    public required IReadOnlyList<TaskPipelineRunRecord> Items { get; init; }
    public required int Total { get; init; }
    public required int Offset { get; init; }
    public required int Limit { get; init; }
    /// <summary>本页之后还有更早的运行（<see cref="Offset"/> + <see cref="Items"/> 条数 &lt; <see cref="Total"/>）。</summary>
    public bool HasMore => Offset + Items.Count < Total;
}

public sealed record TaskPipelineTriggerRecord
{
    public required string TriggerId { get; init; }
    public required string WorkspaceId { get; init; }
    public required string GraphId { get; init; }
    public PipelineTriggerSourceKind SourceKind { get; init; }
    public string SourceAdapter { get; init; } = "http_hook";
    public required string EventType { get; init; }
    public IReadOnlyDictionary<string, string> Filter { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);
    public bool Enabled { get; init; } = true;
    public DateTimeOffset UpdatedAtUtc { get; init; }
}

public sealed record PipelineTriggerEventEnvelope
{
    public int TriggerDepth { get; init; }
    public string? CausationId { get; init; }
    public string? CorrelationId { get; init; }
    public string EventId { get; init; } = $"evt_{Guid.NewGuid():N}";
    public PipelineTriggerSourceKind SourceKind { get; init; } = PipelineTriggerSourceKind.Webhook;
    public string SourceAdapter { get; init; } = "http_hook";
    public required string EventType { get; init; }
    public required string WorkspaceId { get; init; }
    public required string IdempotencyKey { get; init; }
    public string ActorKind { get; init; } = "external";
    public string ActorId { get; init; } = "unknown";
    public string? TaskId { get; init; }
    public string? PayloadJson { get; init; }
    public IReadOnlyDictionary<string, string> Attributes { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);
    public DateTimeOffset OccurredAtUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record PipelineTriggerDispatchResult
{
    public required string EventId { get; init; }
    public bool Deduplicated { get; init; }
    public IReadOnlyList<string> TriggeredRunIds { get; init; } = Array.Empty<string>();
}

public sealed record TaskPipelineTriggerDeliveryRecord
{
    public required string WorkspaceId { get; init; }
    public required string IdempotencyKey { get; init; }
    public required string EventId { get; init; }
    public string EventType { get; init; } = string.Empty;
    public PipelineTriggerSourceKind SourceKind { get; init; } = PipelineTriggerSourceKind.Webhook;
    public string SourceAdapter { get; init; } = string.Empty;
    public IReadOnlyList<string> TriggeredRunIds { get; init; } = Array.Empty<string>();
    public string? PayloadJson { get; init; }
    public DateTimeOffset OccurredAtUtc { get; init; }
}

public sealed record TaskPipelineCustomEventRecord
{
    public required string WorkspaceId { get; init; }
    public required string EventType { get; init; }
    public required string DisplayName { get; init; }
    public string Description { get; init; } = string.Empty;
    public string SamplePayloadJson { get; init; } = "{}";
    public DateTimeOffset UpdatedAtUtc { get; init; }
}

public sealed record TaskPipelineCustomHookRecord
{
    public required string WorkspaceId { get; init; }
    public required string HookId { get; init; }
    public required string Name { get; init; }
    /// <summary>onEnter | onTurnSettled | onCompleted | onRejected | onFailed | onNeedHuman</summary>
    public string LifecycleEvent { get; init; } = "onCompleted";
    /// <summary>emitEvent | notifyMainAgent | webhook</summary>
    public string Action { get; init; } = "emitEvent";
    public string? TargetEventType { get; init; }
    public string? PayloadTemplate { get; init; }
    public string Description { get; init; } = string.Empty;
    public bool Enabled { get; init; } = true;
    public DateTimeOffset UpdatedAtUtc { get; init; }
}

public sealed record PipelineNodeAgentTurnRequest
{
    public EventCausationContext? Causation { get; init; }
    public string? ExecutorMode { get; init; }
    public long? ExpiresAt { get; init; }
    public int Attempt { get; init; } = 1;
    public string ActorId { get; init; } = "system";
    public string? TaskId { get; init; }
    public required string WorkspaceId { get; init; }
    public required string RunId { get; init; }
    public required string RootSessionId { get; init; }
    public required string SubSessionId { get; init; }
    public required PipelineNodeSpec Node { get; init; }
    public required string WorkingDirectoryPath { get; init; }
    public required string Prompt { get; init; }
    public IReadOnlyList<TaskPipelineNodeMessageRecord> ConversationHistory { get; init; } = Array.Empty<TaskPipelineNodeMessageRecord>();
    public int LoopIndex { get; init; } = 1;
    /// <summary>运行启动时显式指定的默认执行模型路由。</summary>
    public string? RunDefaultRouteKey { get; init; }
    /// <summary>Workflow 模板全局默认执行模型路由。</summary>
    public string? GraphDefaultRouteKey { get; init; }
}

public sealed record PipelineNodeAgentTurnResult
{
    public PuddingCode.Models.TokenUsageDto? Usage { get; init; }
    public bool Succeeded { get; init; }
    public string Reply { get; init; } = string.Empty;
    public string? Reasoning { get; init; }
    public string? ToolCallsJson { get; init; }
    /// <summary>真实子代理运行 ID（run_...），用于关联 SubAgentRun 归档与诊断。</summary>
    public string? SubAgentRunId { get; init; }
    /// <summary>真实子会话 ID（ws-...-sub-...）。</summary>
    public string? ActualSubSessionId { get; init; }
    public string? Error { get; init; }
    public bool BudgetExhausted { get; init; }
    public string? ResolvedRouteKey { get; init; }
    public string? ResolvedRouteSource { get; init; }
}

/// <summary>Server-owned executable input. Only non-secret model identifiers cross the durable queue.</summary>
public sealed record WorkflowNodeInvocation(PipelineNodeAgentTurnRequest Request, string ProviderId,
    string ModelId, string? RouteSource)
{
    public const string ResultEvent = "workflow.node.result";
    [System.Text.Json.Serialization.JsonIgnore]
    public string OperationId => "workflow-node-" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
        System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { Request.WorkspaceId, Request.RunId, Request.Node.NodeId, Request.Attempt, Request.LoopIndex })))[..44];
}

public interface IWorkflowNodeTurnQueue
{
    Task<string> EnqueueAsync(WorkflowNodeInvocation invocation, CancellationToken ct);
    Task<PipelineNodeAgentTurnResult> SubmitAsync(WorkflowNodeInvocation invocation, CancellationToken ct);
    Task<bool> TryStartAsync(string commandId, string executionRunId, CancellationToken ct);
}

public interface IWorkflowNodeTurnExecutor
{
    Task<PipelineNodeAgentTurnResult> ExecuteAcceptedAsync(WorkflowNodeInvocation invocation,
        RuntimeExecutionIdentity execution, CancellationToken ct);
}

public sealed record PipelineCheckerRequest
{
    public required string WorkspaceId { get; init; }
    public required string RunId { get; init; }
    public required PipelineNodeSpec Node { get; init; }
    public required string SubAgentReply { get; init; }
    public IReadOnlyList<PipelineL1CheckResult> L1Results { get; init; } = Array.Empty<PipelineL1CheckResult>();
    public WorkspaceIsolationSnapshot? IsolationSnapshot { get; init; }
    public int LoopIndex { get; init; } = 1;
    public int MaxLoops { get; init; } = 3;
    /// <summary>运行启动时显式指定的默认检查器模型路由。</summary>
    public string? RunDefaultCheckerRouteKey { get; init; }
    /// <summary>Workflow 模板全局默认检查器模型路由。</summary>
    public string? GraphDefaultCheckerRouteKey { get; init; }
}

public sealed record PipelineOperatorEvalRequest
{
    public required string WorkspaceId { get; init; }
    public required string RunId { get; init; }
    public required PipelineNodeSpec Node { get; init; }
    public required string InputText { get; init; }
    public string? RunDefaultRouteKey { get; init; }
    public string? GraphDefaultRouteKey { get; init; }
}

public sealed record PipelineOperatorEvalResult
{
    public bool Succeeded { get; init; }
    public bool Passed { get; init; }
    public string? FiredPort { get; init; }
    public string? OutputJson { get; init; }
    public string? SelectedLabel { get; init; }
    public double? Score { get; init; }
    public double? Probability { get; init; }
    public double? Confidence { get; init; }
    public string SummaryMarkdown { get; init; } = string.Empty;
    public string? Error { get; init; }
    public string? RawJson { get; init; }
}

/// <summary>节点子代理执行、Jev 算子评估（分类器/打分器/判断器）与 L2 Checker 分类器适配端口。</summary>
public interface ITaskPipelineNodeAgentRunner
{
    Task<PipelineNodeAgentTurnResult> RunNodeTurnAsync(
        PipelineNodeAgentTurnRequest request,
        CancellationToken cancellationToken = default);

    Task<PipelineL2CheckerVerdict> EvaluateNodeTurnAsync(
        PipelineCheckerRequest request,
        CancellationToken cancellationToken = default);

    Task<PipelineOperatorEvalResult> EvaluateOperatorNodeAsync(
        PipelineOperatorEvalRequest request,
        CancellationToken cancellationToken = default)
        => Task.FromResult(new PipelineOperatorEvalResult
        {
            Succeeded = false,
            Passed = false,
            Error = "未注册 Jev 算子评估器实现。"
        });
}

public sealed record SavePipelineDslRequest
{
    public required string WorkspaceId { get; init; }
    public required string Source { get; init; }
    public string Language { get; init; } = "auto";
    public int? ExpectedCurrentRevision { get; init; }
    public string Actor { get; init; } = "user";
}

public sealed record PipelineStartSlot(string SlotId, string GraphId, bool Required = true);

public sealed record StartPipelineRunRequest
{
    public string? RequestId { get; init; }
    public int? ExpectedTaskVersion { get; init; }
    public IReadOnlyList<PipelineStartSlot> AdditionalSlots { get; init; } = [];
    public required string WorkspaceId { get; init; }
    public required string GraphId { get; init; }
    public string? TaskId { get; init; }
    public string? RootSessionId { get; init; }
    public string? Title { get; init; }
    public string? InputPayloadJson { get; init; }
    public string? InitialPrompt { get; init; }
    /// <summary>启动时显式指定的默认执行模型路由（格式 provider/model 或 inherit_workspace_default）。</summary>
    public string? DefaultNodeRouteKey { get; init; }
    /// <summary>启动时显式指定的默认检查器/判定器模型路由。</summary>
    public string? DefaultCheckerRouteKey { get; init; }
    public string Actor { get; init; } = "user";
    public string? TriggerEventId { get; init; }
}

public sealed record EditPipelineHandoffRequest
{
    public required string RunId { get; init; }
    public required string FromNodeId { get; init; }
    public int? ExpectedVersion { get; init; }
    public string? SummaryMarkdown { get; init; }
    public string DownstreamContextMode { get; init; } = "append";
    public string DownstreamMessageMarkdown { get; init; } = string.Empty;
    public string? Comment { get; init; }
    public string Actor { get; init; } = "user";
}

/// <summary>统一任务流水线 Control Plane 服务契约（UI / 主代理工具 / 触发器共用）。</summary>
public interface ITaskPipelineService
{
    Task<IReadOnlyList<TaskPipelineDefinitionRecord>> ListDefinitionsAsync(string workspaceId, CancellationToken ct = default);
    Task<TaskPipelineDefinitionRecord?> GetDefinitionAsync(string workspaceId, string graphId, CancellationToken ct = default);
    Task<TaskPipelineDefinitionRecord> SaveDefinitionFromDslAsync(SavePipelineDslRequest request, CancellationToken ct = default);
    Task<bool> DeleteDefinitionAsync(string workspaceId, string graphId, CancellationToken ct = default);
    Task<TaskPipelineDefinitionRecord> SeedIssueToCommitTemplateAsync(string workspaceId, string actor = "system", CancellationToken ct = default);
    Task<TaskPipelineDefinitionRecord> SeedMainAgentDirectTemplateAsync(string workspaceId, string actor = "system", CancellationToken ct = default);

    Task<IReadOnlyList<TaskPipelineRunRecord>> ListRunsAsync(string workspaceId, string? taskId = null, int limit = 50,
        CancellationToken ct = default, string? rootSessionId = null);
    /// <summary>分页读取运行列表（updated_at 倒序，同刻按 run_id 倒序以保证翻页稳定），并返回同口径总数。</summary>
    Task<TaskPipelineRunPage> ListRunsPageAsync(string workspaceId, string? taskId = null, int limit = 50, int offset = 0,
        CancellationToken ct = default, string? rootSessionId = null);
    Task<TaskPipelineRunRecord?> GetRunAsync(string runId, CancellationToken ct = default);
    Task<TaskPipelineRunRecord> StartRunAsync(StartPipelineRunRequest request, CancellationToken ct = default);
    Task<TaskPipelineRunRecord> PauseRunAsync(string runId, string actor = "user", CancellationToken ct = default);
    Task<TaskPipelineRunRecord> ResumeRunAsync(string runId, string actor = "user", CancellationToken ct = default);
    Task<TaskPipelineRunRecord> CancelRunAsync(string runId, string actor = "user", CancellationToken ct = default);
    Task<TaskPipelineRunRecord> RollbackRunToNodeAsync(string runId, string targetNodeId, string? reason = null, string actor = "user", CancellationToken ct = default);

    Task<TaskPipelineRunRecord> UpdateNodeApprovalGateAsync(string runId, string nodeId, PipelineApprovalGateMode mode, string actor = "user", CancellationToken ct = default);
    Task<TaskPipelineRunRecord> ApproveNodeAsync(string runId, string nodeId, string? note = null, string? updatedDownstreamMessage = null, string actor = "user", CancellationToken ct = default);
    Task<TaskPipelineRunRecord> RejectNodeAsync(string runId, string nodeId, string reason, string actor = "user", CancellationToken ct = default);
    Task<TaskPipelineRunRecord> SendMessageToNodeAgentAsync(string runId, string nodeId, string content, bool resumeIfWaiting = true, string actor = "user", string role = "user", CancellationToken ct = default);
    Task<TaskPipelineRunRecord> EscalateNodeToMainAgentAsync(string runId, string nodeId, string? reason = null, string actor = "user", CancellationToken ct = default);
    Task<TaskPipelineHandoffRecord> EditHandoffAsync(EditPipelineHandoffRequest request, CancellationToken ct = default);

    /// <summary>驱动指定 Run 执行一步就绪节点（供 Worker 后台轮询及测试确定性单步驱动）。</summary>
    Task<bool> ExecuteNextReadyNodeAsync(string runId, CancellationToken ct = default);

    /// <summary>Phase 3 触发器注册与多源事件路由。</summary>
    Task<IReadOnlyList<TaskPipelineTriggerRecord>> ListTriggersAsync(string workspaceId, CancellationToken ct = default);
    Task<TaskPipelineTriggerRecord> UpsertTriggerAsync(TaskPipelineTriggerRecord trigger, CancellationToken ct = default);
    Task<bool> DeleteTriggerAsync(string workspaceId, string triggerId, CancellationToken ct = default);
    Task<PipelineTriggerDispatchResult> DispatchTriggerEventAsync(PipelineTriggerEventEnvelope envelope, CancellationToken ct = default);
    Task<IReadOnlyList<TaskPipelineTriggerDeliveryRecord>> ListTriggerDeliveriesAsync(string workspaceId, int limit = 50, CancellationToken ct = default);

    /// <summary>自定义事件与可复用 Hook 注册表。</summary>
    Task<IReadOnlyList<TaskPipelineCustomEventRecord>> ListCustomEventsAsync(string workspaceId, CancellationToken ct = default);
    Task<TaskPipelineCustomEventRecord> UpsertCustomEventAsync(TaskPipelineCustomEventRecord record, CancellationToken ct = default);
    Task<bool> DeleteCustomEventAsync(string workspaceId, string eventType, CancellationToken ct = default);

    Task<IReadOnlyList<TaskPipelineCustomHookRecord>> ListCustomHooksAsync(string workspaceId, CancellationToken ct = default);
    Task<TaskPipelineCustomHookRecord> UpsertCustomHookAsync(TaskPipelineCustomHookRecord record, CancellationToken ct = default);
    Task<bool> DeleteCustomHookAsync(string workspaceId, string hookId, CancellationToken ct = default);
}
