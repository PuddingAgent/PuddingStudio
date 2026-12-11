using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Primitives;
using PuddingPlatform.Services.AgentChat;

namespace PuddingPlatform.Controllers.Api;

/// <summary>
/// 统一会话打开与分页 API（阶段 C3b；Plan §5.1–§5.3）。
/// <para>
/// 旧 <c>/api/workspaces/{ws}/agents/{agentId}/conversation</c> 仍保留到前端阶段 D 切换；
/// 本控制器只读、无事件重放、无摘要补建，失败返回稳定 code。
/// </para>
/// </summary>
[ApiController]
[WorkspaceEvidenceAccess(workflowSessionsOnly: true)]
[Authorize]
[Route("api")]
public sealed class ConversationOpenApiController(
    AgentMainSessionResolver sessionResolver,
    ConversationOpenQueryService queryService) : ControllerBase
{
    /// <summary>Agent 主会话统一打开快照；支持 ETag/If-None-Match 304。</summary>
    [HttpGet("workspaces/{workspaceId}/agents/{agentId}/conversation-open")]
    public async Task<ActionResult<ConversationOpenSnapshot>> OpenAgentConversation(
        string workspaceId,
        string agentId,
        [FromQuery] int? messageLimit,
        CancellationToken ct)
    {
        var session = await sessionResolver.ResolveAsync(
            workspaceId, ResolveOwnerUserId(), agentId, ct);
        if (session is null)
        {
            return NotFound(new
            {
                code = "conversation_not_found",
                message = "No resolvable main conversation for this agent.",
            });
        }

        var snapshot = await queryService.OpenAsync(session.SessionId, messageLimit, ct);
        var etag = $"\"{snapshot.RepresentationTag}\"";
        Response.Headers.ETag = new StringValues(etag);

        if (Request.Headers.IfNoneMatch.Any(value => string.Equals(value, etag, StringComparison.Ordinal)))
            return StatusCode(StatusCodes.Status304NotModified);

        return Ok(snapshot);
    }

    /// <summary>按需读取失败回合的持久诊断，不增加首屏快照体积。</summary>
    [HttpGet("conversations/{conversationId}/turns/{turnId}/diagnostic")]
    public async Task<IActionResult> GetTurnDiagnostic(
        string conversationId, string turnId, CancellationToken ct)
    {
        try
        {
            var diagnostic = await queryService.GetTurnDiagnosticAsync(conversationId, turnId, ct);
            return diagnostic is null ? NotFound() : Ok(diagnostic.Value);
        }
        catch (ConversationQueryException ex)
        {
            return BadRequest(new { code = ex.Code, message = ex.Message });
        }
    }

    /// <summary>历史消息键集分页；游标绑定 conversation 与稳定排序。</summary>
    [HttpGet("conversations/{conversationId}/history")]
    public async Task<ActionResult<ConversationHistoryPage>> GetHistory(
        string conversationId,
        [FromQuery] long? beforeCreatedAt,
        [FromQuery] string? beforeMessageId,
        [FromQuery] int? limit,
        CancellationToken ct)
    {
        try
        {
            var page = await queryService.GetHistoryPageAsync(
                new ConversationHistoryQuery(conversationId, beforeCreatedAt, beforeMessageId, limit),
                ct);
            return Ok(page);
        }
        catch (ConversationQueryException ex)
        {
            return BadRequest(new { code = ex.Code, message = ex.Message });
        }
    }

    /// <summary>过程明细 canonical sequence 分页；空展示页也返回可前进扫描边界。</summary>
    [HttpGet("conversations/{conversationId}/process")]
    public async Task<ActionResult<ConversationProcessPage>> GetProcess(
        string conversationId,
        [FromQuery] string? turnId,
        [FromQuery] long? beforeSequence,
        [FromQuery] long? throughSequence,
        [FromQuery] int? limit,
        CancellationToken ct)
    {
        try
        {
            var page = await queryService.GetProcessPageAsync(
                new ConversationProcessQuery(conversationId, turnId, beforeSequence, throughSequence, limit),
                ct);
            return Ok(page);
        }
        catch (ConversationQueryException ex)
        {
            return BadRequest(new { code = ex.Code, message = ex.Message });
        }
    }

    /// <summary>单条消息正文有界分段读取；普通短消息一次返回全文。</summary>
    [HttpGet("conversations/{conversationId}/messages/{messageId}/content")]
    public async Task<ActionResult<ConversationMessageContentPage>> GetMessageContent(
        string conversationId,
        string messageId,
        [FromQuery] long? offsetBytes,
        [FromQuery] int? maxBytes,
        CancellationToken ct)
    {
        try
        {
            var page = await queryService.GetMessageContentAsync(
                conversationId, messageId, offsetBytes, maxBytes, ct);
            return Ok(page);
        }
        catch (ConversationQueryException ex)
        {
            if (string.Equals(ex.Code, "message_not_found", StringComparison.Ordinal))
                return NotFound(new { code = ex.Code, message = ex.Message });
            return BadRequest(new { code = ex.Code, message = ex.Message });
        }
    }

    private string ResolveOwnerUserId() =>
        // 统一使用稳定用户 ID（sub/nameidentifier）；Identity.Name 是显示名
        // （如 Administrator），与 SessionRecord.OwnerUserId（admin/single-user）不是同一口径。
        User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
        ?? User.Identity?.Name
        ?? "single-user";
}
