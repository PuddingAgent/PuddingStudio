namespace PuddingCode.Tasks;

public sealed record TaskEvidenceInput
{
    public int ExpectedVersion { get; init; }
    public string? StepKey { get; init; }
    public string? Status { get; init; }
    public string? SkipReason { get; init; }
    public string? CommentId { get; init; }
    public string? AcceptanceCriteria { get; init; }
    public string[]? TestSpec { get; init; }
    public string? Reason { get; init; }
    public string? Branch { get; init; }
    public string? HeadCommit { get; init; }
    public string[]? ExecutedChecks { get; init; }
    public string? Summary { get; init; }
    public string? ReviewerId { get; init; }
    public string? ReviewId { get; init; }
    public string? Decision { get; init; }
    public string? MergeCommit { get; init; }
}

public interface ITaskEvidenceActions
{
    Task<string?> ReminderAsync(string workspaceId, string agentId, string sessionId, CancellationToken ct);
    Task<object> ExecuteEvidenceAsync(string workspaceId, string taskId, string agentId,
        string action, TaskEvidenceInput input, CancellationToken ct);
}
