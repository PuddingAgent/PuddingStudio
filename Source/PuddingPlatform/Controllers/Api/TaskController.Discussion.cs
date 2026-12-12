using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Abstractions;
using PuddingCode.Models;
using PuddingCode.Tasks;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.MessageFabric;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatform.Controllers.Api;

public partial class TaskController
{
    [HttpPost("{taskId}/resolve-discussion")]
    public async Task<ActionResult<TaskDto>> ResolveDiscussion(
        string workspaceId, string taskId, [FromBody] CommandDto request, CancellationToken ct)
    {
        try
        {
            var task = await _commands.PatchAsync(workspaceId, taskId, request.ExpectedVersion,
                null, null, null, null, null, null, null, null, null,
                WorkspaceTaskStatus.Completed, ResolveAuthorId(), ct, resolveDiscussion: true);
            return Ok(ToDto(task));
        }
        catch (TaskStoreException ex) { return ToError(ex); }
    }

    [HttpGet("{taskId}/discussion")]
    public async Task<ActionResult<TaskPostPage>> Discussion(
        string workspaceId, string taskId, [FromQuery] long? before, CancellationToken ct)
    {
        try { return Ok(await new TaskDiscussionService(_dbFactory).ReadAsync(workspaceId, taskId, before, ct)); }
        catch (TaskStoreException ex) { return ToError(ex); }
    }

    [HttpGet("{taskId}/history")]
    public async Task<IActionResult> History(string workspaceId, string taskId, CancellationToken ct)
    {
        if (await _store.GetTaskAsync(workspaceId, taskId, ct) == null) return NotFound();
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var events = await db.TaskEvents.AsNoTracking()
            .Where(e => e.WorkspaceId == workspaceId && e.TaskId == taskId)
            .OrderByDescending(e => e.Sequence).Take(200)
            .Select(e => new { e.EventId, e.CreatedAtUtc, e.AgentId, Kind = TaskWireMaps.EventTypeToString(e.EventType) })
            .ToListAsync(ct);
        var assignments = await db.TaskAssignmentAttempts.AsNoTracking()
            .Where(a => a.WorkspaceId == workspaceId && a.TaskId == taskId)
            .OrderByDescending(a => a.AttemptNumber).Take(100)
            .Select(a => new { a.AttemptId, a.AgentId, a.CreatedAtUtc, a.ReleasedAtUtc, Status = a.Status.ToString() })
            .ToListAsync(ct);
        return Ok(new { events, assignments });
    }

    [HttpPost("{taskId}/discussion")]
    [RequestSizeLimit(TaskDiscussionService.MaxBytes + 256 * 1024)]
    public async Task<ActionResult<TaskPost>> PublishPost(
        string workspaceId, string taskId, [FromForm] TaskPostForm form,
        [FromServices] WorkspaceRoomParticipantProvider participants, CancellationToken ct)
    {
        if (form.Mention != null && !await CanInvite(participants, workspaceId, taskId, form.Mention, ct))
            return BadRequest(new { message = "该智能体无法接收邀请，请重新选择。" });
        if (form.File is { Length: > TaskDiscussionService.MaxBytes or 0 })
            return BadRequest(new { message = "请选择非空且不超过 8 MB 的文件。" });
        try
        {
            using var stream = new MemoryStream();
            if (form.File != null) await form.File.CopyToAsync(stream, ct);
            var draft = new TaskPostDraft(form.Content ?? "", form.ReplyTo, form.Deliverable,
                form.File?.FileName, form.File == null ? null : stream.ToArray(), form.Mention);
            return Ok(await new TaskDiscussionService(_dbFactory).WriteAsync(workspaceId, taskId,
                TaskCommentAuthorKind.User, ResolveAuthorId(), draft, ct));
        }
        catch (TaskStoreException ex) { return ToError(ex); }
    }

    [HttpGet("{taskId}/discussion/{commentId}/file")]
    public async Task<IActionResult> DownloadPostFile(string workspaceId, string taskId, string commentId, CancellationToken ct)
    {
        try
        {
            var file = await new TaskDiscussionService(_dbFactory).FileAsync(workspaceId, taskId, commentId, ct);
            if (file == null) return NotFound();
            Response.Headers["X-Content-Type-Options"] = "nosniff";
            Response.Headers.CacheControl = "private, no-store";
            return File(file.Value.Bytes, "application/octet-stream", file.Value.Name);
        }
        catch (TaskStoreException ex) { return ToError(ex); }
    }

    // Retry uses the persisted recipient and message ID. No free-form targets, broadcast or private chat transcript.
    [HttpPost("{taskId}/discussion/{commentId}/invite")]
    public async Task<IActionResult> InviteToPost(string workspaceId, string taskId, string commentId,
        [FromServices] WorkspaceRoomParticipantProvider participants,
        [FromServices] IMessageSystem messages, CancellationToken ct)
    {
        var user = ResolveAuthorId();
        if (user == null) return NotFound();
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var row = await (from c in db.TaskComments
                         join d in db.TaskPostDetails on c.CommentId equals d.CommentId
                         join t in db.WorkspaceTasks on c.TaskId equals t.TaskId
                         where c.WorkspaceId == workspaceId && t.WorkspaceId == workspaceId && c.TaskId == taskId &&
                               c.CommentId == commentId && c.AuthorKind == TaskCommentAuthorKind.User && c.AuthorId == user
                         select new { d.Mention, t.Title, c.Content }).SingleOrDefaultAsync(ct);
        if (row?.Mention == null || !await CanInvite(participants, workspaceId, taskId, row.Mention, ct))
            return NotFound();
        await messages.SendAsync(new MessageEnvelope
        {
            MessageId = commentId, RoomId = "task-" + taskId, Audience = MessageAudiences.Direct,
            Visibility = MessageVisibilities.Private,
            From = new MessageAddress { Kind = MessageEndpointKinds.User, WorkspaceId = workspaceId, Id = user },
            To = [new MessageAddress { Kind = MessageEndpointKinds.Agent, WorkspaceId = workspaceId, Id = row.Mention }],
            Content = $"任务讨论邀请《{row.Title}》。请用 manage_tasks(action=comments, task_id={taskId}) 阅读，" +
                      $"用 manage_tasks(action=comment, task_id={taskId}, reply_to={commentId}, content=答复) 在原任务下回复。" +
                      "仅参与讨论，未指派执行。请勿引用私人会话。\n" + row.Content,
            Metadata = new Dictionary<string, string> { ["source"] = "task_discussion", ["taskId"] = taskId, ["commentId"] = commentId },
        }, ct);
        return Ok(new { commentId });
    }

    private static async Task<bool> CanInvite(WorkspaceRoomParticipantProvider participants, string ws,
        string taskId, string agent, CancellationToken ct) =>
        (await participants.GetParticipantsAsync(ws, "task-" + taskId, ct: ct))
        .Any(p => p.Kind == MessageEndpointKinds.Agent && p.EndpointId == agent && p.CanReceive);
}

public sealed record TaskPostForm(string? Content, string? ReplyTo, bool Deliverable, string? Mention, IFormFile? File);
