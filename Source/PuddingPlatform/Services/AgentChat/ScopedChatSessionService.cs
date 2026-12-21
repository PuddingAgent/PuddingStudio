using PuddingChatScope;
using PuddingCode.Platform;

namespace PuddingPlatform.Services.AgentChat;

public sealed class ScopedChatSessionService(
    ISessionRepository sessions,
    AgentMainSessionResolver main,
    IWorkspaceAgentCatalog catalog,
    IScopedChatGrants grants) : IScopedChatSessionService
{
    public async Task<ScopedSessionBinding?> EnsureSessionAsync(ScopedSessionKey key,
        string? sessionId = null, CancellationToken ct = default)
    {
        var (entry, grant) = await AuthorizeAsync(key, ChatOperation.Open, ct);
        if (entry is null) return null;
        var canCreate = entry.Identity.Allows(key, grant, ChatOperation.Create)
            && sessionId is null && !string.IsNullOrWhiteSpace(entry.TemplateId);

        SessionRecord? session;
        if (key.Scope == SessionScope.ResidentMain)
        {
            session = await main.ResolveKnownAsync(key.WorkspaceId, key.OwnerUserId, key.AgentId, entry.MainSessionId, ct);
            if (session is null && canCreate)
                session = await sessions.EnsureMainAsync(key.WorkspaceId, "agent", key.AgentId,
                    entry.TemplateId!, key.OwnerUserId, null, ct);
            if (!MatchesMain(session, key)) return null;
        }
        else
        {
            var id = key.TaskSessionId();
            if (sessionId is not null && sessionId != id) return null;
            session = await sessions.GetAsync(id, ct);
            if (session is null && canCreate)
                session = await sessions.EnsureTaskChatAsync(new SessionRecord
                {
                    SessionId = id, WorkspaceId = key.WorkspaceId, OwnerUserId = key.OwnerUserId,
                    PrincipalKind = "task-chat", PrincipalId = key.TaskId, AgentInstanceId = key.AgentId,
                    AgentTemplateId = entry.TemplateId!, ChannelId = "task-chat",
                    SessionType = SessionType.TaskSession, SessionRole = SessionRole.Task,
                }, ct);
            if (!MatchesTask(session, key, id)) return null;
        }
        if (session is null || (sessionId is not null && session.SessionId != sessionId)) return null;
        return new(session.SessionId, key.Scope, session.Status == SessionStatus.Frozen
            || !entry.Identity.Allows(key, grant, ChatOperation.Submit));
    }

    public async Task<bool> CanAccessAsync(ScopedSessionKey key, string sessionId, ChatOperation operation,
        CancellationToken ct = default)
    {
        var (entry, _) = await AuthorizeAsync(key, operation, ct);
        if (entry is null) return false;
        var session = key.Scope == SessionScope.ResidentMain
            ? await main.ResolveKnownAsync(key.WorkspaceId, key.OwnerUserId, key.AgentId, entry.MainSessionId, ct)
            : await sessions.GetAsync(sessionId, ct);
        if (session is null || session.SessionId != sessionId ||
            (session.Status == SessionStatus.Frozen && operation is not (ChatOperation.Open or ChatOperation.History)))
            return false;
        return key.Scope == SessionScope.ResidentMain
            ? MatchesMain(session, key) : MatchesTask(session, key, key.TaskSessionId());
    }

    private async Task<(ChatAgentEntry? Entry, ChatGrant Grant)> AuthorizeAsync(
        ScopedSessionKey key, ChatOperation operation, CancellationToken ct)
    {
        if (!key.IsValid) return default;
        var grant = await grants.GetAsync(key.WorkspaceId, key.OwnerUserId, key.TaskId, ct);
        if (grant == ChatGrant.None) return default;
        var entry = await catalog.FindChatAgentAsync(key.WorkspaceId, key.AgentId, ct);
        return entry?.Identity.Allows(key, grant, operation) == true ? (entry, grant) : default;
    }

    private static bool MatchesMain(SessionRecord? session, ScopedSessionKey key) =>
        AgentMainSessionResolver.IsUsable(session, key.WorkspaceId, key.OwnerUserId)
        && (session!.AgentInstanceId ?? session.PrincipalId) == key.AgentId;

    private static bool MatchesTask(SessionRecord? session, ScopedSessionKey key, string id) =>
        session is { PrincipalKind: "task-chat", SessionRole: SessionRole.Task, SessionType: SessionType.TaskSession }
        && session.SessionId == id && session.WorkspaceId == key.WorkspaceId && session.OwnerUserId == key.OwnerUserId
        && session.PrincipalId == key.TaskId && session.AgentInstanceId == key.AgentId;
}
