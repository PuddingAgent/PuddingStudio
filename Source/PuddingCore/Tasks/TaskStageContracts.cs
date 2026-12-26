namespace PuddingCode.Tasks;

public sealed record StageChecklistItemDto(string ItemId, string Code, string Title, string Source,
    string? RulePackId, bool Required, bool Checked = false, string? Evidence = null,
    string? CheckedBy = null, DateTimeOffset? CheckedAtUtc = null);

public record DispatchPolicyStepConfigDto(string StageKey, string Title, bool Enabled, bool RequireHumanApproval,
    string GateMode, string[] AllowedPoolIds, string[] ExcludedModelPatterns, string[] PreferredAgentIds,
    string PromptTemplate, string[] RulePackIds, int MaxRounds = 3, int TimeoutSeconds = 1800, bool AutoPush = false,
    string AgentAcquisitionMode = "inherit_pool");

public sealed record DispatchPolicyTemplateDto(string TemplateId, string WorkspaceId, string Name,
    string? Description, bool IsSystem, bool IsDefault, DispatchPolicyStepConfigDto[] Steps,
    int Version, DateTimeOffset UpdatedAtUtc);

public sealed record VerificationRule(string Code, string Title, bool Required);
public sealed record VerificationRulePackDto(string PackId, string WorkspaceId, string Name, string? Description,
    string Scope, string? OwnerUserId, string PromptInstructions, VerificationRule[] ChecklistItems,
    bool IsEnabled, bool IsSystem, int Version, DateTimeOffset UpdatedAtUtc);

public sealed record StageCounts(int Research, int Plan, int Implement, int Verify);
public sealed record WorkspaceDispatchThrottlingDto(string WorkspaceId, bool Enabled = true,
    bool AutoResearchBacklogEnabled = true, int MaxConcurrentResearch = 2, int MaxConcurrentPlan = 2,
    int MaxConcurrentImplement = 2, int MaxConcurrentVerify = 2, int MaxConcurrentPerCliAgent = 1,
    string PriorityStrategy = "priority_then_fifo", StageCounts? ActiveCounts = null, int Revision = 1,
    DateTimeOffset? UpdatedAtUtc = null);

public sealed record StageCheckInput(string ItemId, bool Checked, string? Evidence);
public sealed record StageRequest
{
    public string? TemplateId { get; init; }
    public string? DispatchPolicyTemplateId { get; init; }
    public string[]? VerificationRulePackIds { get; init; }
    public bool? AutoStart { get; init; }
    public bool? AutoDispatchEnabled { get; init; }
    public bool? InitializeStages { get; init; }
    public string[]? TaskIds { get; init; }
    public string? Priority { get; init; }
    public string? ExecutionWindow { get; init; }
    public string? PreferredAgentId { get; init; }
    public string? AgentId { get; init; }
    public string? Role { get; init; }
    public string? RoleTag { get; init; }
    public string? StageId { get; init; }
    public int? ExpectedVersion { get; init; }
    public int? ExpectedTaskVersion { get; init; }
    public string? TargetStageKey { get; init; }
    public string? Reason { get; init; }
    public string? Decision { get; init; }
    public string? DeliveryId { get; init; }
    public StageCheckInput[]? Items { get; init; }
    public string? Summary { get; init; }
    public string? Evidence { get; init; }
    public string? Worktree { get; init; }
    public string? Branch { get; init; }
    public string? HeadCommit { get; init; }
    public string? ChangedFilesSummary { get; init; }
    public string[]? ExecutedChecks { get; init; }
    public string? Title { get; init; }
    public string? Goal { get; init; }
    public string? PromptTemplate { get; init; }
    public string? AgentAcquisitionMode { get; init; }
    public string[]? AllowedPoolIds { get; init; }
    public string[]? ExcludedModelPatterns { get; init; }
    public string[]? PreferredAgentIds { get; init; }
    public string[]? RulePackIds { get; init; }
    public bool? RequireHumanApproval { get; init; }
    public string? GateMode { get; init; }
    public int? MaxRounds { get; init; }
    public int? TimeoutSeconds { get; init; }
}

public sealed class StageException(string code, int status = 400) : Exception(code)
{
    public string Code => Message;
    public int Status => status;
}

public interface ITaskStageActions
{
    Task<object> ExecuteAgentAsync(string workspace, string agent, string action, string? taskId,
        StageRequest request, CancellationToken ct);
}
