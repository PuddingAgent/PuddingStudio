using Microsoft.AspNetCore.Mvc;
using PuddingCode.Platform;
using PuddingController.Services;

namespace PuddingController.Controllers;

/// <summary>Session 查询 API。</summary>
[ApiController]
[Route("api/[controller]")]
public class SessionController : ControllerBase
{
    private readonly InMemorySessionRepository _sessions;
    private readonly ILogger<SessionController> _logger;

    public SessionController(
        InMemorySessionRepository sessions,
        ILogger<SessionController> logger)
    {
        _sessions = sessions;
        _logger = logger;
    }

    [HttpGet("{sessionId}")]
    public async Task<ActionResult<SessionRecord>> Get(string sessionId, CancellationToken ct)
    {
        var session = await _sessions.GetAsync(sessionId, ct);
        return session is null or { PrincipalKind: "task-chat" } ? NotFound() : Ok(session);
    }

    [HttpGet("workspace/{workspaceId}")]
    public async Task<ActionResult<IReadOnlyList<SessionRecord>>> ListByWorkspace(string workspaceId, CancellationToken ct)
    {
        var list = await _sessions.QueryAsync(workspaceId: workspaceId, ct: ct);
        return Ok(list.Where(s => s.PrincipalKind != "task-chat").ToList());
    }

    /// <summary>DELETE /api/session/{sessionId} — 删除会话</summary>
    [HttpDelete("{sessionId}")]
    public async Task<IActionResult> Delete(string sessionId, CancellationToken ct)
    {
        if (sessionId.StartsWith("tchat-", StringComparison.OrdinalIgnoreCase)) return NotFound();
        await _sessions.DeleteAsync(sessionId, ct);
        return NoContent();
    }

    /// <summary>PUT /api/session/{sessionId} — 更新会话（标题/状态等）</summary>
    [HttpPut("{sessionId}")]
    public async Task<ActionResult<SessionRecord>> Update(
        string sessionId, [FromBody] UpdateSessionRequest req, CancellationToken ct)
    {
        var session = await _sessions.GetAsync(sessionId, ct);
        if (session is null or { PrincipalKind: "task-chat" }) return NotFound();

        var updated = session;
        if (req.Title is not null)
            updated = updated with { Title = req.Title };
        if (req.Status is not null)
            updated = updated with { Status = req.Status.Value };

        await _sessions.UpdateAsync(updated, ct);
        return Ok(updated);
    }

    /// <summary>POST /api/session — 显式创建新会话（内部 API，由 PlatformApiClient 调用）</summary>
    [HttpPost]
    public async Task<ActionResult<SessionRecord>> Create(
        [FromBody] CreateSessionRequest req, CancellationToken ct)
    {
        var userId = User.Identity?.Name ?? "admin";
        var title = string.IsNullOrWhiteSpace(req.Title)
            ? await BuildDefaultTitleAsync(req.WorkspaceId, req.AgentTemplateId, req.DefaultTitleBase, ct)
            : req.Title.Trim();
        var session = new SessionRecord
        {
            SessionId = Guid.NewGuid().ToString("N"),
            WorkspaceId = req.WorkspaceId,
            AgentTemplateId = req.AgentTemplateId,
            ChannelId = "admin",
            OwnerUserId = userId,
            SessionType = SessionType.ServiceSession,
            Status = SessionStatus.Active,
            Title = title,
        };
        await _sessions.CreateAsync(session, ct);
        return CreatedAtAction(nameof(Get), new { sessionId = session.SessionId }, session);
    }

    /// <summary>POST /api/session/main — 确保 workspace 内某个 Agent 或 Group 的主线会话存在。</summary>
    [HttpPost("main")]
    public async Task<ActionResult<SessionRecord>> EnsureMain(
        [FromBody] EnsureMainSessionRequest req,
        CancellationToken ct)
    {
        var principalKind = req.PrincipalKind.Trim().ToLowerInvariant();
        if (principalKind is not "agent" and not "group")
            return BadRequest(new { message = "principalKind must be agent or group" });

        var owner = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? User.Identity?.Name ?? "admin";
        return Ok(await _sessions.EnsureMainAsync(req.WorkspaceId, principalKind, req.PrincipalId,
            req.AgentTemplateId, owner, req.Title, ct));
    }

    /// <summary>
    /// POST /api/session/main/rebind — 将 principal 的 Main 所有权转移到后继会话。
    /// </summary>
    [HttpPost("main/rebind")]
    public async Task<ActionResult<SessionRecord>> RebindMain(
        [FromBody] RebindMainSessionRequest req,
        CancellationToken ct)
    {
        var principalKind = req.PrincipalKind.Trim().ToLowerInvariant();
        if (principalKind is not "agent" and not "group")
            return BadRequest(new { message = "principalKind must be agent or group" });

        try
        {
            var session = await _sessions.RebindMainAsync(
                req.WorkspaceId,
                principalKind,
                req.PrincipalId,
                req.SuccessorSessionId,
                ct);
            return Ok(session);
        }
        catch (KeyNotFoundException ex)
        {
            _logger.LogWarning(ex, "[SessionApi] RebindMain failed workspace={Workspace} principalKind={Kind} principal={Principal}",
                req.WorkspaceId, principalKind, req.PrincipalId);
            return NotFound(new { message = "未找到指定的会话或主线。" });
        }
        catch (IOException ex)
        {
            var errorId = Guid.NewGuid().ToString("N")[..12];
            var nativeErrorCode = ex.HResult & 0xffff;
            var writeAttempts = ex.Data["atomic_write_attempts"] as int?;
            _logger.LogError(ex,
                "[SessionApi] Main binding persistence failed errorId={ErrorId} workspace={Workspace} successor={Successor} nativeErrorCode={NativeErrorCode} writeAttempts={WriteAttempts}",
                errorId, req.WorkspaceId, req.SuccessorSessionId, nativeErrorCode, writeAttempts);
            return StatusCode(StatusCodes.Status500InternalServerError, new
            {
                errorCode = "session.persistence_failed", errorId, nativeErrorCode, writeAttempts,
                message = "主会话绑定保存失败，请检查存储诊断。",
            });
        }
    }

    private async Task<string?> BuildDefaultTitleAsync(
        string workspaceId,
        string agentTemplateId,
        string? defaultTitleBase,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(defaultTitleBase))
            return null;

        var titleBase = defaultTitleBase.Trim();
        var sessions = await _sessions.QueryAsync(workspaceId: workspaceId, ct: ct);
        var maxSequence = sessions
            .Where(s => s.AgentTemplateId.Equals(agentTemplateId, StringComparison.OrdinalIgnoreCase))
            .Select(s => TryReadSequence(s.Title, titleBase, out var sequence) ? sequence : 0)
            .DefaultIfEmpty(0)
            .Max();

        return $"{titleBase}{maxSequence + 1}";
    }

    private static bool TryReadSequence(string? title, string titleBase, out int sequence)
    {
        sequence = 0;
        var normalized = (title ?? string.Empty).Trim();
        if (normalized.Equals(titleBase, StringComparison.Ordinal))
        {
            sequence = 1;
            return true;
        }

        if (!normalized.StartsWith(titleBase, StringComparison.Ordinal))
            return false;

        var suffix = normalized[titleBase.Length..].Trim();
        return int.TryParse(suffix, out sequence) && sequence > 0;
    }
}

/// <summary>更新会话请求</summary>
public sealed record UpdateSessionRequest
{
    public string? Title { get; init; }
    public SessionStatus? Status { get; init; }
}

public sealed record CreateSessionRequest
{
    public required string WorkspaceId { get; init; }
    public required string AgentTemplateId { get; init; }
    public string? Title { get; init; }
    public string? DefaultTitleBase { get; init; }
}

public sealed record EnsureMainSessionRequest
{
    public required string WorkspaceId { get; init; }
    public required string PrincipalKind { get; init; }
    public required string PrincipalId { get; init; }
    public required string AgentTemplateId { get; init; }
    public string? Title { get; init; }
}

public sealed record RebindMainSessionRequest
{
    public required string WorkspaceId { get; init; }
    public required string PrincipalKind { get; init; }
    public required string PrincipalId { get; init; }
    public required string SuccessorSessionId { get; init; }
}
