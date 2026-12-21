using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Platform;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingChatScope;

namespace PuddingPlatform.Controllers.Api;

/// <summary>Session 历史查询 JSON API（供 Admin SPA 调用）。</summary>
[ApiController]
[ServiceFilter<ScopedChatAccessFilter>]
[WorkspaceEvidenceAccess(workflowSessionsOnly: true)]
[Route("api/sessions")]
public partial class SessionApiController : ControllerBase
{
    private readonly PlatformApiClient _api;
    private readonly IDbContextFactory<PlatformDbContext> _dbFactory;
    private readonly SessionTitleService _sessionTitleService;
    private readonly WorkspaceAgentFileService _workspaceAgentFileService;
    private readonly SessionRedirectStore _redirectStore;
    private readonly ILogger<SessionApiController> _logger;

    public SessionApiController(
        PlatformApiClient api,
        IDbContextFactory<PlatformDbContext> dbFactory,
        SessionTitleService sessionTitleService,
        WorkspaceAgentFileService workspaceAgentFileService,
        SessionRedirectStore redirectStore,
        ILogger<SessionApiController> logger)
    {
        _api = api;
        _dbFactory = dbFactory;
        _sessionTitleService = sessionTitleService;
        _workspaceAgentFileService = workspaceAgentFileService;
        _redirectStore = redirectStore;
        _logger = logger;
    }

    /// <summary>GET /api/sessions?workspaceId=xxx</summary>
    [Authorize]
    [HttpGet]
    public async Task<ActionResult<List<SessionRecord>>> List(
        [FromQuery] string? workspaceId, CancellationToken ct, [FromQuery] bool channelOnly = false)
    {
        if (!string.IsNullOrWhiteSpace(workspaceId))
            return Ok(await ListWorkspaceAsync(workspaceId, channelOnly, ct));

        // The internal session API only lists by workspace. Never request its
        // collection root, or merge a global catalog without checking read access.
        var user = ChatOwner.Stable(User);
        if (string.IsNullOrEmpty(user)) return Unauthorized();
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var workspaces = await db.Workspaces.AsNoTracking().Where(w => w.IsEnabled)
            .Select(w => w.WorkspaceId).ToListAsync(ct);
        var sessions = new List<SessionRecord>();
        foreach (var id in workspaces)
        {
            if (await WorkspaceAccessQuery.FindUserTypeAsync(db, id, user, WorkspaceAccessPolicy.ReadOnly, ct) == null)
                continue;
            sessions.AddRange(await ListWorkspaceAsync(id, channelOnly, ct));
        }
        return Ok(sessions.OrderByDescending(s => s.LastActiveAt).ToList());
    }

    private async Task<List<SessionRecord>> ListWorkspaceAsync(string workspaceId, bool channelOnly, CancellationToken ct)
    {
        var hotList = await _api.GetSessionsAsync(workspaceId, ct);
        // The visible channel catalog is bounded and does not scan/backfill transcript history on each poll.
        if (channelOnly) return hotList.Where(x => x.PrincipalKind == "channel" && x.Status != SessionStatus.Frozen)
            .OrderByDescending(x => x.LastActiveAt).Take(100).ToList();
        var merged = await MergeTranscriptBackfillAsync(hotList, workspaceId, ct);
        return merged.Where(x => x.Status != SessionStatus.Frozen && !ScopedSessionKey.IsTaskSession(x.SessionId)).ToList();
    }

    /// <summary>GET /api/sessions/{sessionId}</summary>
    [HttpGet("{sessionId}")]
    public async Task<ActionResult<SessionRecord>> Get(string sessionId, CancellationToken ct)
    {
        var session = HttpContext.Features.Get<AuthorizedTaskChat>()?.Session ?? await _api.GetSessionAsync(sessionId, ct);
        session ??= await BuildTranscriptBackfillSessionAsync(sessionId, ct);
        return session is null ? NotFound() : Ok(session);
    }

    /// <summary>DELETE /api/sessions/{sessionId} — 删除会话</summary>
    [HttpDelete("{sessionId}")]
    public async Task<IActionResult> Delete(string sessionId, CancellationToken ct)
    {
        await _api.DeleteSessionAsync(sessionId, ct);
        await DeletePlatformSessionArtifactsAsync(sessionId, ct);
        return NoContent();
    }

    /// <summary>PUT /api/sessions/{sessionId}/title — 重命名会话</summary>
    [HttpPut("{sessionId}/title")]
    public async Task<ActionResult<SessionRecord>> Rename(
        string sessionId, [FromBody] RenameSessionRequest req, CancellationToken ct)
    {
        var updateReq = new Services.UpdateSessionRequest { Title = req.Title };
        var session = await _api.UpdateSessionAsync(sessionId, updateReq, ct);
        return session is null ? NotFound() : Ok(session);
    }

    /// <summary>
    /// POST /api/sessions/{sessionId}/archive — 归档会话。
    /// 将 Status 设为 Frozen（Frozen 在会话语境中即"已归档"，隐藏于列表但保留数据）。
    /// </summary>
    [HttpPost("{sessionId}/archive")]
    public async Task<ActionResult<SessionRecord>> Archive(string sessionId, CancellationToken ct)
    {
        var updateReq = new Services.UpdateSessionRequest { Status = SessionStatus.Frozen };
        var session = await _api.UpdateSessionAsync(sessionId, updateReq, ct);
        return session is null ? NotFound() : Ok(session);
    }

    /// <summary>POST /api/sessions — 显式创建新会话</summary>
    [Authorize]
    [HttpPost]
    public async Task<ActionResult<SessionRecord>> Create(
        [FromBody] CreateSessionRequest req, CancellationToken ct)
    {
        var title = string.IsNullOrWhiteSpace(req.Title)
            ? await _sessionTitleService.BuildDefaultTitleAsync(
                req.WorkspaceId,
                req.AgentTemplateId,
                req.DefaultTitleBase,
                ct)
            : req.Title.Trim();
        var session = await _api.CreateSessionAsync(req.WorkspaceId, req.AgentTemplateId, title, ct: ct);
        return session is null
            ? BadRequest()
            : CreatedAtAction(nameof(Get), new { sessionId = session.SessionId }, session);
    }

    /// <summary>POST /api/sessions/main — 确保 Agent 或 Group 的主线会话存在。</summary>
    [Authorize]
    [HttpPost("main")]
    public async Task<ActionResult<SessionRecord>> EnsureMain(
        [FromBody] Services.EnsureMainSessionRequest req,
        [FromServices] ISessionRepository sessions,
        CancellationToken ct)
    {
        var owner = ChatOwner.Identifier(User);
        if (string.IsNullOrWhiteSpace(owner)) return Unauthorized();
        var kind = req.PrincipalKind?.Trim().ToLowerInvariant();
        if (kind is not ("agent" or "group")) return BadRequest();
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        if (await WorkspaceAccessQuery.FindUserTypeAsync(db, req.WorkspaceId, owner, Data.Entities.WorkspaceAccessPolicy.ReadOnly, ct) is null)
            return NotFound();
        if (kind == "agent" && await _workspaceAgentFileService.FindChatAgentAsync(
                req.WorkspaceId, req.PrincipalId, ct) is { IsResident: false }) return NotFound();
        var session = await sessions.EnsureMainAsync(req.WorkspaceId, kind, req.PrincipalId, req.AgentTemplateId, owner, req.Title, ct);
        if (!Services.AgentChat.AgentMainSessionResolver.IsUsable(session, req.WorkspaceId, owner)) return NotFound();

        var responseSession = session;
        if (string.Equals(req.PrincipalKind, "agent", StringComparison.OrdinalIgnoreCase))
        {
            var resolvedSessionId = _redirectStore.Resolve("main", req.WorkspaceId, req.PrincipalId);
            if (string.Equals(resolvedSessionId, "main", StringComparison.OrdinalIgnoreCase))
                resolvedSessionId = _redirectStore.Resolve(session.SessionId, req.WorkspaceId, req.PrincipalId);

            if (!string.Equals(resolvedSessionId, session.SessionId, StringComparison.Ordinal))
            {
                responseSession = await _api.GetSessionAsync(resolvedSessionId, ct)
                    ?? await BuildTranscriptBackfillSessionAsync(resolvedSessionId, ct)
                    ?? session with { SessionId = resolvedSessionId };
                if (!Services.AgentChat.AgentMainSessionResolver.IsUsable(responseSession, req.WorkspaceId, owner)) return NotFound();
                _logger.LogInformation(
                    "Resolved agent main session redirect workspace={WorkspaceId} agent={AgentId} old={OldSessionId} new={NewSessionId}",
                    req.WorkspaceId,
                    req.PrincipalId,
                    session.SessionId,
                    resolvedSessionId);
            }

            try
            {
                await _workspaceAgentFileService.SetAgentMainSessionAsync(
                    req.WorkspaceId,
                    req.PrincipalId,
                    responseSession.SessionId,
                    ct);
            }
            catch (KeyNotFoundException ex)
            {
                _logger.LogWarning(
                    ex,
                    "Unable to persist main session binding to workspace agent manifest: workspace={WorkspaceId} agent={AgentId} session={SessionId}",
                    req.WorkspaceId,
                    req.PrincipalId,
                    responseSession.SessionId);
            }
        }
        return Ok(responseSession);
    }
}

public sealed record RenameSessionRequest
{
    public required string Title { get; init; }
}

public sealed record CreateSessionRequest
{
    public required string WorkspaceId { get; init; }
    public required string AgentTemplateId { get; init; }
    public string? Title { get; init; }
    public string? DefaultTitleBase { get; init; }
}

public partial class SessionApiController
{
    private const string TranscriptBackfillChannelId = "admin-chat";
    private const string TranscriptBackfillOwnerUserId = "admin";
    private const string TranscriptBackfillAgentTemplateId = "global:general-assistant";

    private async Task<List<SessionRecord>> MergeTranscriptBackfillAsync(
        IReadOnlyCollection<SessionRecord> hotList,
        string? workspaceId,
        CancellationToken ct)
    {
        var merged = hotList.ToDictionary(s => s.SessionId, StringComparer.Ordinal);
        var backfill = await BuildTranscriptBackfillSessionsAsync(workspaceId, ct);
        foreach (var session in backfill)
            merged.TryAdd(session.SessionId, session);

        return merged.Values
            .OrderByDescending(s => s.LastActiveAt)
            .ToList();
    }

    private async Task<SessionRecord?> BuildTranscriptBackfillSessionAsync(string sessionId, CancellationToken ct)
    {
        var sessions = await BuildTranscriptBackfillSessionsAsync(null, ct);
        return sessions.FirstOrDefault(s => s.SessionId == sessionId);
    }

    private async Task<List<SessionRecord>> BuildTranscriptBackfillSessionsAsync(string? workspaceId, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var query = db.ConversationCatalogs.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(workspaceId))
            query = query.Where(c => c.WorkspaceId == workspaceId);

        var catalogs = await query.ToListAsync(ct);

        var sessions = new List<SessionRecord>(catalogs.Count);
        foreach (var c in catalogs)
        {
            sessions.Add(new SessionRecord
            {
                SessionId = c.ConversationId,
                WorkspaceId = c.WorkspaceId,
                AgentInstanceId = c.AgentId,
                AgentTemplateId = TranscriptBackfillAgentTemplateId,
                ChannelId = TranscriptBackfillChannelId,
                OwnerUserId = TranscriptBackfillOwnerUserId,
                SessionType = SessionType.ServiceSession,
                Status = MapCatalogStatus(c.Status),
                PrincipalKind = string.IsNullOrWhiteSpace(c.PrincipalId) ? null : "agent",
                PrincipalId = c.PrincipalId,
                Title = c.Title ?? "对话",
                CreatedAt = ParseRecordedAt(c.CreatedAt),
                LastActiveAt = ParseRecordedAt(c.LastActiveAt),
            });
        }

        _logger.LogDebug(
            "[SessionApi] Built transcript session backfill workspace={WorkspaceId} count={Count}",
            workspaceId ?? "*",
            sessions.Count);

        return sessions;
    }

    private static DateTimeOffset ParseRecordedAt(string? value)
    {
        return DateTimeOffset.TryParse(value, out var parsed)
            ? parsed
            : DateTimeOffset.UtcNow;
    }

    private static SessionStatus MapCatalogStatus(string? status) => status switch
    {
        "active" => SessionStatus.Active,
        "idle" => SessionStatus.Idle,
        "completed" => SessionStatus.Completed,
        "failed" => SessionStatus.Failed,
        "frozen" => SessionStatus.Frozen,
        "cancelled" => SessionStatus.Failed, // 取消=终止态，映射 Failed（无 Cancelled 枚举值）
        _ => SessionStatus.Idle,
    };

    private async Task DeletePlatformSessionArtifactsAsync(string sessionId, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var deletedMessages = await db.ChatMessages
            .Where(m => m.SessionId == sessionId)
            .ExecuteDeleteAsync(ct);
        var deletedSubAgents = await db.SessionSubAgents
            .Where(s => s.ParentSessionId == sessionId || s.SubSessionId == sessionId)
            .ExecuteDeleteAsync(ct);
        var deletedCatalog = await db.ConversationCatalogs
            .Where(c => c.ConversationId == sessionId)
            .ExecuteDeleteAsync(ct);

        _logger.LogInformation(
            "[SessionApi] Deleted session artifacts sessionId={SessionId} messages={Messages} subAgents={SubAgents} catalog={Catalog}",
            sessionId,
            deletedMessages,
            deletedSubAgents,
            deletedCatalog);
    }
}
