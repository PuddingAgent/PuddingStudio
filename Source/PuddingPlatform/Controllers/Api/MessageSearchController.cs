using Microsoft.AspNetCore.Authorization;
using PuddingChatScope;
using Microsoft.AspNetCore.Mvc;
using PuddingCode.Abstractions;
using PuddingPlatform.Services;

namespace PuddingPlatform.Controllers.Api;

/// <summary>
/// 消息搜索 API：供前端历史消息模态窗进行全文检索。
/// 按工作区检索消息正文与话题标题。
/// </summary>
[Authorize]
[ApiController]
[RequireWorkspaceAccess(PuddingPlatform.Data.Entities.WorkspaceAccessPolicy.ReadOnly)]
[WorkspaceEvidenceAccess(readOnly: true)]
[Route("api/messages")]
public class MessageSearchController : ControllerBase
{
    private readonly IRawSessionLogService _rawLogs;
    private readonly MessageTopicService _topicService;

    public MessageSearchController(IRawSessionLogService rawLogs, MessageTopicService topicService)
    {
        _rawLogs = rawLogs;
        _topicService = topicService;
    }

    /// <summary>
    /// 搜索消息（全文检索 + 话题标题搜索）。
    /// POST /api/messages/search
    /// </summary>
    [HttpPost("search")]
    public async Task<IActionResult> Search(
        [FromBody] MessageSearchRequest request,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.WorkspaceId))
            return BadRequest(new { message = "workspaceId is required." });
        var dayOnly = string.IsNullOrWhiteSpace(request.Query)
            && !string.IsNullOrWhiteSpace(request.FromDay) && request.FromDay == request.ToDay;
        if (!dayOnly && (string.IsNullOrWhiteSpace(request.Query) || request.Query.Length > 256))
            return BadRequest(new { message = "query is required." });

        var limit = Math.Clamp(request.Limit <= 0 ? 20 : request.Limit, 1, 50);

        // 1. 全文检索消息转录
        var grepResult = await _rawLogs.GrepMessagesAsync(new RawSessionLogSearchRequest
        {
            WorkspaceId = request.WorkspaceId,
            Query = dayOnly ? string.Empty : request.Query,
            Day = dayOnly ? request.FromDay : null,
            FromDay = request.FromDay,
            ToDay = request.ToDay,
            Limit = limit,
        }, ct);
        if (grepResult.Status == "contract_error")
            return BadRequest(new { message = grepResult.Error });
        if (grepResult.Status == "unavailable")
            return StatusCode(503, new { message = "会话检索暂时不可用，请稍后重试。" });

        // 2. 话题搜索（如果请求）
        var topics = request.SearchTopics && !dayOnly
            ? await _topicService.SearchTopicsAsync(request.WorkspaceId, request.Query, limit, ct)
            : [];

        return Ok(new
        {
            grepResult.Coverage,
            matches = grepResult.Matches.Where(m => !ScopedSessionKey.IsTaskSession(m.SessionId)).Select(m => new
            {
                m.SessionId,
                m.WorkspaceId,
                m.Day,
                m.SequenceNum,
                m.EventType,
                m.RecordedAt,
                m.Snippet,
                m.EvidenceRef,
                m.FullContent,
                kind = "message",
            }),
            topics = topics.Where(t => !ScopedSessionKey.IsTaskSession(t.SessionId)).Select(t => new
            {
                t.MessageId,
                t.TopicTitle,
                t.SessionId,
                t.WorkspaceId,
                t.CreatedAt,
                kind = "topic",
            }),
            grepResult.HasMore,
        });
    }
}

/// <summary>消息搜索请求体。</summary>
public sealed record MessageSearchRequest
{
    public string WorkspaceId { get; init; } = string.Empty;
    public string Query { get; init; } = string.Empty;
    public bool SearchTopics { get; init; } = true;
    public int Limit { get; init; } = 20;
    public string? FromDay { get; init; }
    public string? ToDay { get; init; }
}
