using PuddingCode.Abstractions;
using PuddingCode.Models;

namespace PuddingCode.Platform;

/// <summary>
/// 潜意识整合任务。
/// </summary>
public record ConsolidationJob
{
    public required string SessionId { get; init; }
    public required string WorkspaceId { get; init; }
    public required string AgentId { get; init; }
    public required string AgentTemplateId { get; init; }
    /// <summary>用户刚发送的消息文本（可选，避免 SessionId 跨系统映射问题）。</summary>
    public string? LastUserMessage { get; init; }
    /// <summary>Agent 的回复文本（可选，同上）。</summary>
    public string? LastAssistantReply { get; init; }
    /// <summary>会话压缩阶段显意识 LLM 提取的待保存记忆线索。</summary>
    public IReadOnlyList<string> MemoryNotes { get; init; } = [];

    /// <summary>
    /// 入队时刻随作业携带的**提案型**元数据（G8-D3）。
    /// <para>当前唯一写入者是潜意识周期作业的「节奏决定记录」，键以 <c>rhythm_</c> 开头且带
    /// proposed/configured 前缀 —— 明确标注「这只是一种提案，不代表已生效」。</para>
    /// <para>⛔ 默认 <c>null</c>（而非空字典）：record 的相等性对引用型成员按引用比较，
    /// 若默认新建空字典，会让「两个本应相等的作业」变成不等价 —— 此处刻意保持零语义漂移。
    /// 消费方（如结果信封透传）须自行处理 <c>null</c>。</para>
    /// </summary>
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }
}

public sealed record SubconsciousMemoryScope
{
    public required string WorkspaceId { get; init; }
    public required string AgentId { get; init; }
    public string? AgentTemplateId { get; init; }
    public required string SessionId { get; init; }
    public string? MemoryLibraryId { get; init; }
}

public static class SubconsciousJobTypes
{
    public const string MemoryConsolidateSession = "memory.consolidate_session";
    public const string AutoDream = "memory.auto_dream";
    public const string ExtractPatterns = "skill.extract_patterns";
    public const string ImproveSkills = "skill.improve";
    public const string SkillCurate = "skill.curate";
}

public sealed record SubconsciousJobEnqueueRequest
{
    public required string JobType { get; init; }
    public required string IdempotencyKey { get; init; }
    public string? SourceHookName { get; init; }
    public string? SourceEventId { get; init; }
    public string? SourceCompactionId { get; init; }
    public required ConsolidationJob Job { get; init; }
}

public sealed record SubconsciousJobQueueItem
{
    public required string JobId { get; init; }
    public required string JobType { get; init; }
    public required string IdempotencyKey { get; init; }
    public required string Status { get; init; }
    public int RetryCount { get; init; }
    public string? LeaseOwner { get; init; }
    public long? LeaseUntil { get; init; }
    public string? SourceHookName { get; init; }
    public string? SourceEventId { get; init; }
    public string? SourceCompactionId { get; init; }
    public required ConsolidationJob Job { get; init; }
}

public static class SubconsciousJobResultKinds
{
    public const string MemoryMaintenancePlanDryRun = "memory_maintenance_plan.dry_run";
    public const string MemoryWikiPageUpdate = "memory_wiki_page_update.v1";
    public const string MemoryAutoDream = "memory.auto_dream.v1";
    public const string SkillPatternExtraction = "skill.pattern_extraction.v1";
    public const string SkillImprovement = "skill.improvement.v1";
    public const string SkillCuration = "skill.curation_report.v1";
}

public static class SubconsciousJobResultStatuses
{
    public const string Accepted = "accepted";
    public const string Rejected = "rejected";
    public const string Quarantined = "quarantined";
    public const string Completed = "completed";
}

public static class SubconsciousJobResultDecisions
{
    public const string AcceptForExecution = "accept_for_execution";
    public const string RejectComplete = "reject_complete";
    public const string RetryLater = "retry_later";
    public const string DeferForRecheck = "defer_for_recheck";
    public const string ExecutionCompleted = "execution_completed";
}

public static class SubconsciousJobResultNextActions
{
    public const string EnqueueForExecution = "enqueue_for_execution";
    public const string CompleteRejected = "complete_rejected";
    public const string RetryJob = "retry_job";
    public const string CompleteQuarantined = "complete_quarantined";
    public const string CompleteJob = "complete_job";
}

public sealed record SubconsciousJobResultEnvelope
{
    public string Schema { get; init; } = "pudding.subconscious_job_result.v1";
    public required string Kind { get; init; }
    public required string Status { get; init; }
    public string Decision { get; init; } = SubconsciousJobResultDecisions.RejectComplete;
    public string NextAction { get; init; } = SubconsciousJobResultNextActions.CompleteRejected;
    public string? PlanId { get; init; }
    public bool Valid { get; init; }
    public int OperationCount { get; init; }
    public int ErrorCount { get; init; }
    public string? Summary { get; init; }
    public IReadOnlyList<string> ErrorCodes { get; init; } = [];
    public IReadOnlyList<MemoryWriteResultEnvelope> MemoryWriteResults { get; init; } = [];
    public IReadOnlyDictionary<string, string> Metadata { get; init; } =
        new Dictionary<string, string>(StringComparer.Ordinal);
}

public static class SubconsciousSchedulingSkipReasons
{
    public const string Disabled = "skip_disabled";
    public const string DryRun = "would_lease";
    public const string ForegroundBusy = "skip_foreground_busy";
    public const string Cooldown = "skip_cooldown";
    public const string WorkspaceLimit = "skip_workspace_limit";
    public const string GlobalLimit = "skip_global_limit";
    public const string SessionLimit = "skip_session_limit";
    public const string BudgetExhausted = "skip_budget_exhausted";
    public const string BackoffNotElapsed = "skip_backoff_not_elapsed";
    public const string NoEligibleJob = "skip_no_eligible_job";
}

public sealed record SubconsciousJobLeaseQuery
{
    public IReadOnlySet<string> ExcludedWorkspaceIds { get; init; } =
        new HashSet<string>(StringComparer.Ordinal);

    public IReadOnlySet<string> ExcludedSessionIds { get; init; } =
        new HashSet<string>(StringComparer.Ordinal);

    public int? MaxRetryCount { get; init; }
}

public sealed record SubconsciousJobQueueStats
{
    public int Pending { get; init; }
    public int Retrying { get; init; }
    public int Processing { get; init; }
    public int Completed { get; init; }
    public int DeadLetter { get; init; }

    public IReadOnlyDictionary<string, int> ProcessingByWorkspace { get; init; } =
        new Dictionary<string, int>(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, int> ProcessingBySession { get; init; } =
        new Dictionary<string, int>(StringComparer.Ordinal);
}

public static class SubconsciousRuntimeStates
{
    public const string Running = "running";
    public const string Paused = "paused";
}

public sealed record SubconsciousRuntimeControlRequest
{
    public string? Reason { get; init; }
    public string? RequestedBy { get; init; }
}

public sealed record SubconsciousRuntimeControlSnapshot
{
    public required string State { get; init; }
    public bool IsPaused { get; init; }
    public string? LastCommand { get; init; }
    public string? Reason { get; init; }
    public string? RequestedBy { get; init; }
    public required DateTimeOffset UpdatedAtUtc { get; init; }
    public SubconsciousJobQueueStats QueueStats { get; init; } = new();
    public IReadOnlyDictionary<string, string> Scheduling { get; init; } =
        new Dictionary<string, string>(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, string> Diagnostics { get; init; } =
        new Dictionary<string, string>(StringComparer.Ordinal);
}

public sealed record SubconsciousSchedulingSkipRequest
{
    public required string Reason { get; init; }
    public string? JobId { get; init; }
    public string? JobType { get; init; }
    public string? WorkspaceId { get; init; }
    public string? SessionId { get; init; }
    public string? AgentId { get; init; }
    public string? AgentTemplateId { get; init; }
    public string? SourceHookName { get; init; }
    public string? SourceEventId { get; init; }
    public string? SourceCompactionId { get; init; }

    public IReadOnlyDictionary<string, string> Details { get; init; } =
        new Dictionary<string, string>(StringComparer.Ordinal);
}

/// <summary>
/// 会话结构化摘要。
/// </summary>
public record SessionSummary
{
    public required string SessionId { get; init; }
    public string? Title { get; init; }
    public List<ExtractedFact> Facts { get; init; } = [];
    public List<ExtractedPreference> Preferences { get; init; } = [];
    public string? OneLineSummary { get; init; }
    public List<string> SuggestedTags { get; init; } = [];
    /// <summary>LLM token 用量（来自 ChatWithUsageAsync，不可用时为 null）</summary>
    public TokenUsageDto? LlmUsage { get; init; }
}

/// <summary>
/// 抽取出的事实项。
/// </summary>
public record ExtractedFact
{
    public required string Statement { get; init; }
    public double Confidence { get; init; } = 0.8;
    public string? SourceMessageId { get; init; }
    /// <summary>事实类型：user|project|feedback|reference（Background Extractor 增强）</summary>
    public string? FactType { get; init; }
    /// <summary>简短标题（≤20字，Background Extractor 增强）</summary>
    public string? Title { get; init; }
    /// <summary>一句话概述（≤50字，Background Extractor 增强）</summary>
    public string? Summary { get; init; }
    /// <summary>推荐标签（Background Extractor 增强）</summary>
    public IReadOnlyList<string>? SuggestedTags { get; init; }
    /// <summary>是否来自 PreCompactFlush（Background Extractor 增强）</summary>
    public bool FromFlush { get; init; }
}

/// <summary>
/// 抽取出的偏好项。
/// </summary>
public record ExtractedPreference
{
    public required string Category { get; init; }
    public required string Key { get; init; }
    public required string Value { get; init; }
    public string? SourceMessageId { get; init; }
}

/// <summary>
/// 记忆仪表盘摘要。
/// </summary>
public record MemoryDashboard
{
    public int TotalBooks { get; init; }
    public int TotalChapters { get; init; }
    public int TotalFacts { get; init; }
    public int TotalPointers { get; init; }
    public DateTimeOffset? LastConsolidationAt { get; init; }
    public List<TagTreeNode> TopTags { get; init; } = [];
}

/// <summary>
/// 记忆搜索请求。
/// </summary>
public record MemorySearchRequest
{
    public string? WorkspaceId { get; init; }
    public string? Query { get; init; }
    public string? TagFilter { get; init; }
    public string? SortBy { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 20;
}

/// <summary>
/// 记忆搜索结果。
/// </summary>
public record MemorySearchResult
{
    public List<MemoryEntryDto> Items { get; init; } = [];
    public int TotalCount { get; init; }
    public int Page { get; init; }
}

/// <summary>
/// 记忆条目 DTO。
/// </summary>
public record MemoryEntryDto
{
    public required string EntryId { get; init; }
    public required string EntryType { get; init; }
    public required string Title { get; init; }
    public required string Content { get; init; }
    public double Importance { get; init; }
    public string? SourceSessionId { get; init; }
    public List<string> Tags { get; init; } = [];
    public DateTimeOffset UpdatedAt { get; init; }
}

/// <summary>
/// 记忆专用 LLM 配置。
/// </summary>
public record MemoryLlmConfig(
    string? Endpoint,
    string? ApiKey,
    string? ModelId)
{
    /// <summary>
    /// Explicit provider identity resolved from the owning Agent role binding.
    /// Memory callers must not infer this value from the model, endpoint or key.
    /// </summary>
    public string? ProviderId { get; init; }

    /// <summary>Invocation profile identity used for audit; provider/model remain authoritative.</summary>
    public string? ProfileId { get; init; }

    /// <summary>Owning execution scope used for usage attribution.</summary>
    public string? WorkspaceId { get; init; }
    public string? SessionId { get; init; }
    public string? AgentInstanceId { get; init; }
    public string? Stage { get; init; }
}
﻿
/// <summary>当前工作区中通过 Auto-Dream 校验的一项候选操作。</summary>
public sealed record AutoDreamChange(string Kind, string BookId, string Title, string CurrentStatus,
    int ChapterCount, string? SourceBookId, string? SourceTitle);

public sealed record AutoDreamPreview(string WorkspaceId, int Suggested, string Summary, IReadOnlyList<AutoDreamChange> Changes);

/// <summary>Auto-Dream 执行报告。由 AutoDreamAsync 返回。</summary>
public sealed record AutoDreamReport
{
    public long DurationMs { get; init; }
    public int Merged { get; init; }
    public int Archived { get; init; }
    public int Deleted { get; init; }
    public int Suggested { get; init; }
    public int Executed { get; init; }
    public string? Summary { get; init; }
    public DateTime Timestamp { get; init; }
}

/// <summary>给 Flash LLM 的记忆库快照。</summary>
public sealed record MemorySnapshot
{
    public int TotalBooks { get; init; }
    public int ActiveBooks { get; init; }
    public int ArchivedBooks { get; init; }
    public int TotalChapters { get; init; }
    public MemorySnapshotBook[] Books { get; init; } = [];
}

public sealed record MemorySnapshotBook
{
    public string BookId { get; init; } = "";
    public string Title { get; init; } = "";
    public string Status { get; init; } = "";
    public string Summary { get; init; } = "";
    public int ChapterCount { get; init; }
    public DateTime? LastUpdated { get; init; }
    public string[] ChapterTitles { get; init; } = [];
}

// ============================================================
// 管道2：经验→SKILL — Pattern Extraction DTOs
// ============================================================

/// <summary>
/// 经验→SKILL 管道第1阶段：从会话中检测到的黄金路径候选。
/// </summary>
public sealed record PatternCandidate
{
    public string SessionId { get; init; } = "";
    public string TurnId { get; init; } = "";
    public string AgentInstanceId { get; init; } = "";
    /// <summary>简短描述（≤30字）</summary>
    public string Title { get; init; } = "";
    /// <summary>这个模式解决什么问题</summary>
    public string Goal { get; init; } = "";
    public int StepsCount { get; init; }
    public bool AllSucceeded { get; init; }
    public int RetryCount { get; init; }
    /// <summary>工具调用序列（按顺序）</summary>
    public string[] ToolSequence { get; init; } = [];
    /// <summary>用户纠正内容（如有）</summary>
    public string? UserCorrection { get; init; }
    /// <summary>置信度 0-1</summary>
    public double Confidence { get; init; }
    /// <summary>提取时的证据摘要</summary>
    public string? Evidence { get; init; }
}

/// <summary>Canonical successful tool trajectory used by the experience-to-Skill pipeline.</summary>
public sealed record SkillEvolutionTrajectory
{
    public required string WorkspaceId { get; init; }
    public required string AgentInstanceId { get; init; }
    public required string SessionId { get; init; }
    public required string TurnId { get; init; }
    public required string Goal { get; init; }
    public IReadOnlyList<SkillEvolutionToolStep> Steps { get; init; } = [];
}

public sealed record SkillEvolutionToolStep
{
    public required string ToolName { get; init; }
    public string Arguments { get; init; } = "{}";
    public string? Output { get; init; }
}

/// <summary>Runtime Agent Skill document used across the MemoryEngine/Runtime boundary.</summary>
public sealed record AgentSkillEvolutionDocument
{
    public required string SkillId { get; init; }
    public required string Name { get; init; }
    public required string Version { get; init; }
    public string? Description { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = [];
    public IReadOnlyList<string> Keywords { get; init; } = [];
    public bool Enabled { get; init; } = true;
    public required string Markdown { get; init; }
}

public sealed record AgentSkillEvolutionWriteRequest
{
    public required string SkillId { get; init; }
    public required string Name { get; init; }
    public required string Version { get; init; }
    public string? Description { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = [];
    public IReadOnlyList<string> Keywords { get; init; } = [];
    public required string Markdown { get; init; }
}

/// <summary>3条件过滤的单一条件评估结果</summary>
public sealed record ConditionCheckResult
{
    public string ConditionName { get; init; } = "";
    public bool Passed { get; init; }
    public string? Reason { get; init; }
}

/// <summary>3条件过滤的完整评估结果</summary>
public sealed record CandidateEvaluation
{
    public bool Promoted { get; init; }
    public string Decision { get; init; } = "skip";  // promote | demote | skip
    public string? Reason { get; init; }
    public ConditionCheckResult[] Checks { get; init; } = [];
}

/// <summary>
/// 经验→SKILL 管道执行报告。
/// </summary>
public sealed record PatternExtractionReport
{
    public long DurationMs { get; init; }
    public int CandidatesFound { get; init; }
    public int Promoted { get; init; }
    public int Merged { get; init; }
    public int Deferred { get; init; }
    public int DemotedToMemory { get; init; }
    public int Skipped { get; init; }
    public string[] CreatedSkillIds { get; init; } = [];
    public string[] UpdatedSkillIds { get; init; } = [];
    public string? Summary { get; init; }
    public DateTime Timestamp { get; init; }
}

/// <summary>
/// Skill 自改进评估结果（Flash LLM 分析单个技能后输出）。
/// </summary>
public sealed record SkillEvaluation
{
    public string SkillId { get; init; } = "";
    public string SkillName { get; init; } = "";
    public string CurrentVersion { get; init; } = "";
    public bool NeedsUpdate { get; init; }
    public string? Reason { get; init; }
    public string[] Findings { get; init; } = [];
}

/// <summary>
/// Skill 自改进执行报告。
/// 由 SubconsciousWorkerService 定时触发（每 4h 检查一次），
/// Flash LLM 评估 auto-generated 技能是否需要原地修补。
/// </summary>
public sealed record SkillImprovementReport
{
    public long DurationMs { get; init; }
    public int Evaluated { get; init; }
    public int Patched { get; init; }
    public int Consolidated { get; init; }
    public int Skipped { get; init; }
    public string[] ImprovedSkillIds { get; init; } = [];
    public string[] DisabledDuplicateSkillIds { get; init; } = [];
    public string? Summary { get; init; }
    public DateTime Timestamp { get; init; }
}

/// <summary>
/// Skill 组合治理（curate）报告。G6 切片为只报告、零写盘：
/// n_after 必须等于 n_before；not_reduced_reason 必填且不得为空。
/// </summary>
public sealed record SkillCurationReport
{
    public long DurationMs { get; init; }
    public int NBefore { get; init; }
    public int NAfter { get; init; }
    public string NotReducedReason { get; init; } = "";
    public int CandidateCount { get; init; }
    public int RetireSuggestionCount { get; init; }

    /// <summary>G7：本轮过 <c>SkillCurationGate</c> 评估的提炼产物条数（默认 0 ⇒ 空生产者路径逐字段零回归）。</summary>
    public int CuratedProductCount { get; init; }

    /// <summary>G7：其中裁决为 shadow（<c>ApplyShadow</c>，即未被拒绝）的条数。</summary>
    public int CuratedShadowCount { get; init; }

    /// <summary>G7：其中被拒绝的条数（含“评估期抛异常”的 fail-closed 计数：未评估 ≠ 已批准）。</summary>
    public int CuratedRejectedCount { get; init; }

    /// <summary>
    /// G4-D7：本轮「家族超限 ⇒ 进入合并评审」产生的**评审请求条数**（默认 0 ⇒ 未提供家族策略时逐字段零回归）。
    /// <para>
    /// ⚠️ 非 0 **只表示“产生了待裁决记录”**，不表示任何技能被禁用/合并（超限的唯一后果是评审请求，
    /// 写盘职权属 L3-b）⇒ 读到非 0 时不应期待 <see cref="NAfter"/> 小于 <see cref="NBefore"/>。
    /// </para>
    /// </summary>
    public int FamilyReviewCount { get; init; }

    public string? Summary { get; init; }
    public DateTime Timestamp { get; init; }
}
