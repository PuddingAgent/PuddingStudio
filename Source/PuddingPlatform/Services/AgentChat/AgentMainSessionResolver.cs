using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PuddingCode.Platform;

namespace PuddingPlatform.Services.AgentChat;

/// <summary>
/// Agent 主会话身份解析（阶段 C3b；Plan §5.1）：redirect → Agent Manifest MainSessionId →
/// canonical <c>FindMainAsync</c>。只做有界点查，**不**再加载整个工作区会话列表。
/// <para>工作区授权后的常驻主线按工作区和智能体匹配。需要个人归属的调用方仍走 ResolveAsync。</para>
/// </summary>
public sealed class AgentMainSessionResolver(
    ISessionRepository sessionRepository,
    IWorkspaceAgentCatalog workspaceAgentCatalog,
    SessionRedirectStore redirectStore,
    ILogger<AgentMainSessionResolver> logger)
{
    private const string DefaultOwnerUserId = "single-user";

    public async Task<SessionRecord?> ResolveAsync(
        string workspaceId,
        string? ownerUserId,
        string agentId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);

        var agent = await TryGetAgentAsync(workspaceId, agentId, ct);
        if (agent is not null && !agent.IsResident) return null;
        return await ResolveKnownAsync(workspaceId, ownerUserId, agentId, agent?.MainSessionId, ct);
    }

    public Task<SessionRecord?> ResolveKnownAsync(string workspaceId, string? ownerUserId, string agentId,
        string? mainSessionId, CancellationToken ct)
        => ResolveCandidateAsync(workspaceId, agentId, mainSessionId, NormalizeOwnerUserId(ownerUserId), ct);

    // Only called after the workspace route filter or scoped chat grants have authorized the actor.
    internal async Task<SessionRecord?> ResolveWorkspaceMainAsync(string workspaceId, string agentId, CancellationToken ct)
    {
        var agent = await TryGetAgentAsync(workspaceId, agentId, ct);
        if (agent is { IsResident: false }) return null;
        return await ResolveKnownWorkspaceMainAsync(workspaceId, agentId, agent?.MainSessionId, ct);
    }

    internal Task<SessionRecord?> ResolveKnownWorkspaceMainAsync(string workspaceId, string agentId,
        string? mainSessionId, CancellationToken ct)
        => ResolveCandidateAsync(workspaceId, agentId, mainSessionId, null, ct);

    private async Task<SessionRecord?> ResolveCandidateAsync(string workspaceId, string agentId,
        string? mainSessionId, string? requiredOwner, CancellationToken ct)
    {
        bool Matches(SessionRecord? candidate) => requiredOwner is null
            ? IsWorkspaceMain(candidate, workspaceId, agentId)
            : IsUsable(candidate, workspaceId, requiredOwner);
        foreach (var sessionId in PreferredSessionIds(redirectStore, workspaceId, agentId, mainSessionId))
        {
            var session = await sessionRepository.GetAsync(sessionId, ct);
            if (Matches(session))
                return session;
        }

        var fallback = await sessionRepository.FindMainAsync(workspaceId, "agent", agentId, ct);
        if (Matches(fallback))
            return fallback;

        if (requiredOwner is not null)
            logger.LogInformation(
                "[AgentMainSessionResolver] No usable main session workspace={WorkspaceId} agent={AgentId} owner={Owner}",
                workspaceId, agentId, requiredOwner);
        return null;
    }

    private static IEnumerable<string> PreferredSessionIds(SessionRedirectStore redirects,
        string workspaceId, string agentId, string? mainSessionId)
    {
        var redirect = redirects.GetMainSession(workspaceId, agentId);
        if (!string.IsNullOrWhiteSpace(redirect) && !string.Equals(redirect, "main", StringComparison.OrdinalIgnoreCase))
            yield return redirect;
        if (!string.IsNullOrWhiteSpace(mainSessionId) && mainSessionId != redirect)
            yield return mainSessionId;
    }

    internal static async Task<SessionRecord?> ResolveFromListAsync(Func<string, CancellationToken, Task<SessionRecord?>> getSession, SessionRedirectStore redirects,
        string workspaceId, string agentId, string? mainSessionId, IReadOnlyList<SessionRecord> sessions, CancellationToken ct)
    {
        foreach (var id in PreferredSessionIds(redirects, workspaceId, agentId, mainSessionId))
        {
            var preferred = sessions.FirstOrDefault(s => s.SessionId == id) ?? await getSession(id, ct);
            if (IsWorkspaceMain(preferred, workspaceId, agentId)) return preferred;
        }
        return sessions.Where(s => IsWorkspaceMain(s, workspaceId, agentId)).MaxBy(s => s.LastActiveAt);
    }

    private async Task<ChatAgentEntry?> TryGetAgentAsync(
        string workspaceId,
        string agentId,
        CancellationToken ct)
    {
        try
        {
            return await workspaceAgentCatalog.FindChatAgentAsync(workspaceId, agentId, ct);
        }
        catch (Exception ex)
        {
            // Agent Manifest 读取失败不应阻断 redirect/canonical fallback 解析；读取路径保持只读。
            logger.LogWarning(
                ex,
                "[AgentMainSessionResolver] Agent catalog read failed workspace={WorkspaceId} agent={AgentId}",
                workspaceId,
                agentId);
            return null;
        }
    }

    internal static async Task<SessionRecord> EnsureResidentMainAsync(
        IServiceProvider services,
        string workspaceId,
        string agentId,
        string? templateId,
        string? actorId,
        string? knownMainSessionId,
        bool resolveExisting,
        CancellationToken ct,
        bool matchAnyOwnerOnResolve = false)
    {
        var owner = string.IsNullOrWhiteSpace(actorId) ? DefaultOwnerUserId : actorId;
        SessionRecord? main = null;
        if (resolveExisting || !string.IsNullOrWhiteSpace(knownMainSessionId))
        {
            var resolver = services.GetService<AgentMainSessionResolver>();
            if (resolver is not null)
            {
                main = matchAnyOwnerOnResolve
                    ? await resolver.ResolveKnownWorkspaceMainAsync(workspaceId, agentId, knownMainSessionId, ct)
                    : await resolver.ResolveKnownAsync(workspaceId, owner, agentId, knownMainSessionId, ct);
            }
            else
            {
                var candidate = await services.GetRequiredService<ISessionRepository>()
                    .FindMainAsync(workspaceId, "agent", agentId, ct);
                if (matchAnyOwnerOnResolve
                    ? IsWorkspaceMain(candidate, workspaceId, agentId)
                    : IsUsable(candidate, workspaceId, owner))
                {
                    main = candidate;
                }
            }
        }

        var created = main is null;
        main ??= await services.GetRequiredService<ISessionRepository>().EnsureMainAsync(
            workspaceId,
            "agent",
            agentId,
            templateId ?? throw new InvalidOperationException("Resident template missing."),
            owner,
            null,
            ct);

        var ownerValid = !created && matchAnyOwnerOnResolve
            ? IsWorkspaceMain(main, workspaceId, agentId)
            : IsUsable(main, workspaceId, owner);
        if (main is not { SessionRole: SessionRole.Main } || string.IsNullOrWhiteSpace(main.SessionId)
            || !ownerValid
            || (main.AgentInstanceId ?? main.PrincipalId) != agentId)
            throw new InvalidOperationException("No usable main session for this resident.");

        return main;
    }

    internal static bool IsWorkspaceMain(SessionRecord? session, string workspaceId, string agentId)
        => session is { SessionRole: SessionRole.Main, SessionType: SessionType.ServiceSession }
           && session.WorkspaceId == workspaceId && !string.IsNullOrWhiteSpace(session.SessionId)
           && !PuddingChatScope.ScopedSessionKey.IsTaskSession(session.SessionId)
           && string.Equals(session.PrincipalKind, "agent", StringComparison.OrdinalIgnoreCase)
           && !string.IsNullOrWhiteSpace(agentId) && (session.PrincipalId ?? session.AgentInstanceId) == agentId
           && (session.AgentInstanceId is null || session.AgentInstanceId == agentId);

    internal static bool IsUsable(SessionRecord? session, string workspaceId, string owner)
        => session is not null
           && session.PrincipalKind != "task-chat" && !PuddingChatScope.ScopedSessionKey.IsTaskSession(session.SessionId)
           && string.Equals(session.WorkspaceId, workspaceId, StringComparison.Ordinal)
           && string.Equals(
               NormalizeOwnerUserId(session.OwnerUserId),
               NormalizeOwnerUserId(owner),
               StringComparison.Ordinal);

    private static string NormalizeOwnerUserId(string? ownerUserId)
        => string.IsNullOrWhiteSpace(ownerUserId) || string.Equals(ownerUserId, "admin", StringComparison.Ordinal)
            ? DefaultOwnerUserId
            : ownerUserId;
}
