namespace PuddingCode.Tasks;

// Discussion is scoped to a workspace task, never to the active chat or a pipeline run.
public sealed record TaskPost(
    long Sequence, string CommentId, string AuthorKind, string? AuthorId, string Content,
    DateTimeOffset CreatedAtUtc, string? ReplyTo, string? Mention, bool Deliverable,
    string? FileName, int FileSize)
{
    // Only the web read model supplies viewer-specific public fields.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TaskPostAuthor? Author { get; init; }
}

public sealed record TaskPostAuthor(string? DisplayName, string Status, string? Username = null,
    string? AvatarUrl = null, string? Role = null, string[]? Capabilities = null);

public sealed record TaskPostDraft(string Content, string? ReplyTo = null, bool Deliverable = false,
    string? FileName = null, byte[]? File = null, string? Mention = null);

public sealed record TaskPostPage(IReadOnlyList<TaskPost> Items, long? Before);

public sealed record TaskPeerAccess(string TaskId, string AgentId, bool Granted, bool Changed);

public interface ITaskDiscussion
{
    Task<TaskPeerAccess> SetPeerAccessAsync(string workspaceId, string taskId, string agentId,
        string managerId, bool granted, CancellationToken ct, string? worktree = null, string? branch = null);
    Task<TaskPostPage> ReadAsync(string workspaceId, string taskId, long? before, CancellationToken ct);
    Task<TaskPost> PostAsAgentAsync(string workspaceId, string taskId, string agentId, TaskPostDraft draft, CancellationToken ct);
    // Unlike board posts, require a live assignment or collaboration grant on this card.
    Task<TaskPost> PostScopedAsync(string workspaceId, string taskId, string agentId, TaskPostDraft draft,
        ActiveTaskRuntimeContext? active, CancellationToken ct);
}
