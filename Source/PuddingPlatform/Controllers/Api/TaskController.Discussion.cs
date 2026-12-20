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
    public Task<ActionResult<TaskDto>> ResolveDiscussion(
        string workspaceId, string taskId, [FromBody] CommandDto request, CancellationToken ct)
        => Conclude(workspaceId, taskId, request, true, ct);

    [HttpPost("{taskId}/accept")]
    public Task<ActionResult<TaskDto>> Accept(
        string workspaceId, string taskId, [FromBody] CommandDto request, CancellationToken ct)
        => Conclude(workspaceId, taskId, request, false, ct);

    private async Task<ActionResult<TaskDto>> Conclude(
        string workspaceId, string taskId, CommandDto request, bool discussion, CancellationToken ct)
    {
        if (!User.IsInRole("admin")) return Forbid();
        try
        {
            var task = await _commands.ConcludeAsync(workspaceId, taskId, request.ExpectedVersion,
                ResolveAuthorId(), discussion, ct);
            return Ok(await ToDtoAsync(task, ct));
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
            .Select(e => new { e.EventId, e.CreatedAtUtc, e.AgentId, e.DecisionCode, Kind = TaskWireMaps.EventTypeToString(e.EventType) })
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
        var invitation = await TaskDiscussionService.ReadInvitationAsync(db, workspaceId, taskId, commentId, user, ct);
        if (invitation == null || !await CanInvite(participants, workspaceId, taskId, invitation.To.Single().Id, ct))
            return NotFound();
        await messages.SendAsync(invitation, ct);
        return Ok(new { commentId });
    }

    private static async Task<bool> CanInvite(WorkspaceRoomParticipantProvider participants, string ws,
        string taskId, string agent, CancellationToken ct) =>
        (await participants.GetParticipantsAsync(ws, "task-" + taskId, ct: ct))
        .Any(p => p.Kind == MessageEndpointKinds.Agent && p.EndpointId == agent && p.CanReceive);
}

public sealed record TaskPostForm(string? Content, string? ReplyTo, bool Deliverable, string? Mention, IFormFile? File);
