namespace PuddingChatScope;

public sealed record ScopedSessionBinding(string SessionId, SessionScope Scope, bool ReadOnly)
{
    public string ConversationId => SessionId;
}

public interface IScopedChatSessionService
{
    Task<ScopedSessionBinding?> EnsureSessionAsync(ScopedSessionKey key, string? sessionId = null,
        CancellationToken ct = default);

    Task<bool> CanAccessAsync(ScopedSessionKey key, string sessionId, ChatOperation operation,
        CancellationToken ct = default);
}

public interface IScopedChatGrants
{
    Task<ChatGrant> GetAsync(string workspaceId, string ownerUserId, string? taskId, CancellationToken ct);
}

// Phase 0 has no production creator, reclaimer or automatic reactivation.
public interface IEphemeralAgentLifecycleService
{
    Task<ChatAgent> CreateForTaskAsync(string workspaceId, string taskId, string templateId, CancellationToken ct);
    Task ReclaimByTaskAsync(string workspaceId, string taskId, CancellationToken ct);
    Task ReactivateForTaskAsync(string workspaceId, string taskId, string agentId, CancellationToken ct);
}
