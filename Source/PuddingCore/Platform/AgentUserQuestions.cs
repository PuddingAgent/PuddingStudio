using PuddingCode.Tools;

namespace PuddingCode.Platform;

public sealed record QuestionImage(string Url, string? Caption = null);
public sealed record QuestionOption(string Id, string Label, bool Recommended = false);
public sealed record QuestionItem(string Id, string Kind, string Prompt, bool Required = false,
    QuestionOption[]? Options = null, bool AllowOther = false, string? Placeholder = null);

public sealed record AskUserQuestionArgs
{
    [ToolParam("问题单标题")]
    public required string Title { get; init; }
    [ToolParam("说明提问背景和需要用户决定的事项")]
    public required string Description { get; init; }
    [ToolParam("至少一题。每题 {id,kind,prompt,required?,placeholder?,options?}。kind 为 single_select、multi_select 或 free_text。选择题必须提供 options 数组，每项 {id,label,recommended?}，自动允许其他意见。")]
    public required QuestionItem[] Questions { get; init; }
    [ToolParam("可选附图数组，每项 {url,caption?}，使用站内路径或 HTTPS 地址")]
    public QuestionImage[]? Images { get; init; }
}

// Only a running tool or a live Hub turn can supply the route. It is never part of the tool input.
public sealed record QuestionOrigin(string WorkspaceId, string AgentId, string SessionId,
    string UserId, string SourceKind, string? TaskId);

public sealed record QuestionDispatched(string QuestionId, string Status = "pending",
    string Message = "Question dispatched to user; wait for user reply in next turn.");

public interface IAgentUserQuestionDispatcher
{
    Task<QuestionDispatched> AskAsync(QuestionOrigin origin, AskUserQuestionArgs args, CancellationToken ct);
}

public sealed record AgentQuestionDto(string QuestionId, string WorkspaceId, string AgentId, string AgentName,
    string AgentSourceKind, string SessionId, string? TaskId, string Title, string Description,
    QuestionImage[] Images, QuestionItem[] Questions, string Status, DateTimeOffset CreatedAtUtc,
    DateTimeOffset? AnsweredAtUtc, string? ResolvedByClient, string? DeliveryState, string? DeliveredMessageId);

public interface IAgentUserQuestionStore
{
    Task<IReadOnlyList<AgentQuestionDto>> ListAsync(string userId, string? workspaceId, string status, CancellationToken ct);
    Task<AgentQuestionDto?> GetAsync(string userId, string questionId, CancellationToken ct);
}

public sealed record QuestionAnswerItem(string QuestionId, string[]? SelectedOptionIds = null,
    string? OtherText = null, string? FreeText = null);
public sealed record QuestionAnswerRequest(string IdempotencyKey, QuestionAnswerItem[]? Answers = null,
    string? OverrideFeedback = null);

// Trusted checkpoint committed with the user message and the execution command.
public sealed record QuestionAnswerCheckpoint(string QuestionId, string AgentSourceKind, string Client, QuestionAnswerRequest Answer);
