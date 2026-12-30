using PuddingPlatform.Services;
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
    private async Task<bool> CanWriteTaskAsync(string workspaceId, CancellationToken ct)
    {
        if (ResolveAuthorId() is not { Length: > 0 } actor) return false;
        if (HttpContext.Features.Get<AuthorizedWorkspace>() is { } access)
            return access.Actor == actor && access.WorkspaceId == workspaceId && access.Level >= WorkspaceAccessPolicy.Write;
        if (User.IsInRole("admin")) return true;
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await Services.WorkspaceAccessQuery.GetEffectiveAccessAsync(db, workspaceId, actor, ct)
            >= WorkspaceAccessPolicy.Write;
    }

    [HttpPost("{taskId}/resolve-discussion")]
    public Task<ActionResult<TaskDto>> ResolveDiscussion(
        string workspaceId, string taskId, [FromBody] CommandDto request, CancellationToken ct)
        => Conclude(workspaceId, taskId, request, true, ct);

    [HttpPost("{taskId}/withdraw-assignment")]
    public async Task<ActionResult<TaskDto>> WithdrawAssignment(
        string workspaceId, string taskId, [FromBody] CommandDto request, CancellationToken ct)
    {
        if (!await CanWriteTaskAsync(workspaceId, ct)) return Forbid();
        try
        {
            var result = await _commands.WithdrawAssignmentAsync(workspaceId, taskId, request.ExpectedVersion,
                request.ExpectedAssignmentId, ResolveAuthorId(), ct);
            return Ok(await ToDtoAsync(result, ct));
        }
        catch (TaskStoreException ex) { return ToError(ex); }
    }

    [HttpPost("{taskId}/submit-verification")]
    [HttpPost("{taskId}/submit_verification")]
    public async Task<ActionResult<TaskVerificationSubmission>> SubmitVerification(
        string workspaceId, string taskId, [FromBody] CommandDto request, CancellationToken ct)
    {
        if (!await CanWriteTaskAsync(workspaceId, ct)) return Forbid();
        try
        {
            return Accepted(await _commands.SubmitVerificationAsync(workspaceId, taskId, request.ExpectedVersion,
                ResolveAuthorId(), request.DeliverableId, ct));
        }
        catch (TaskStoreException ex) { return ToError(ex); }
    }

    [HttpGet("{taskId}/verification/{gateRunId}")]
    public async Task<IActionResult> VerificationEvidence(string workspaceId, string taskId, string gateRunId,
        CancellationToken ct)
    {
        if (!User.IsInRole("admin") || ResolveAuthorId() is not { Length: > 0 } actor) return Forbid();
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        if (await Services.WorkspaceAccessQuery.FindUserTypeAsync(db, workspaceId, actor, WorkspaceAccessPolicy.Write, ct)
            != UserType.Admin) return Forbid();
        var status = await db.Database.SqlQuery<string>($"""
            SELECT status AS Value FROM gate_runs WHERE gate_run_id={gateRunId} AND workspace_id={workspaceId}
              AND target_id={taskId} AND source IN ('post','assignment') AND action='complete'
            """).SingleOrDefaultAsync(ct);
        if (status == null) return NotFound();
        var snapshot = await TaskGateQueue.SnapshotAsync(db, gateRunId, ct);
        var rows = await db.Database.SqlQuery<string>($"""
            SELECT report AS Value FROM gate_machine_reports WHERE run_id={gateRunId} ORDER BY check_id
            """).ToListAsync(ct);
        var ticket = await db.Database.SqlQuery<string>($"""
            SELECT ticket AS Value FROM gate_task_returns WHERE run_id={gateRunId}
            """).SingleOrDefaultAsync(ct);
        return Ok(new
        {
            gateRunId, status, snapshot?.Commit, snapshot?.Policy.BaseCommit, snapshot?.Diff, snapshot?.Requirements,
            checks = rows.Select(GateJson.Read<TaskGateReport>), snapshot?.Policy.ReviewerAgentId,
            ticket = ticket == null ? null : GateJson.Read<object>(ticket)
        });
    }

    [HttpPost("{taskId}/verification/{gateRunId}/decision")]
    public async Task<IActionResult> DecideVerification(string workspaceId, string taskId, string gateRunId,
        [FromBody] bool approved, CancellationToken ct, [FromQuery] int? expectedVersion = null)
    {
        if (!User.IsInRole("admin") || ResolveAuthorId() is not { Length: > 0 } actor) return Forbid();
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await TaskGateQueue.DecideAsync(db, workspaceId, taskId, gateRunId, actor, approved, ct, expectedVersion)
            ? NoContent() : Conflict();
    }

    [HttpPost("{taskId}/accept")]
    public Task<ActionResult<TaskDto>> Accept(
        string workspaceId, string taskId, [FromBody] CommandDto request, CancellationToken ct)
        // Signing a verified delivery is distinct from submitting it or resolving a discussion.
        => User.IsInRole("admin") ? Conclude(workspaceId, taskId, request, false, ct)
            : Task.FromResult<ActionResult<TaskDto>>(Forbid());

    private async Task<ActionResult<TaskDto>> Conclude(
        string workspaceId, string taskId, CommandDto request, bool discussion, CancellationToken ct)
    {
        if (!await CanWriteTaskAsync(workspaceId, ct)) return Forbid();
        try
        {
            var task = await _commands.ConcludeAsync(workspaceId, taskId, request.ExpectedVersion,
                ResolveAuthorId(), discussion, ct, request.ExpectedVerificationId);
            return Ok(await ToDtoAsync(task, ct));
        }
        catch (TaskStoreException ex) { return ToError(ex); }
    }

    private Task<TaskPost[]> WithAuthorsAsync(string workspace, IReadOnlyList<TaskPost> posts, CancellationToken ct) =>
        _postAuthors.ReadAsync(workspace, posts, ResolveAuthorId(), User.IsInRole("admin"),
            HttpContext.Connection.RemoteIpAddress is { } ip && System.Net.IPAddress.IsLoopback(ip), ct);

    [HttpGet("{taskId}/discussion")]
    public async Task<ActionResult<TaskPostPage>> Discussion(
        string workspaceId, string taskId, [FromQuery] long? before, CancellationToken ct)
    {
        try
        {
            var page = await new TaskDiscussionService(_dbFactory).ReadAsync(workspaceId, taskId, before, ct);
            return Ok(page with { Items = await WithAuthorsAsync(workspaceId, page.Items, ct) });
        }
        catch (TaskStoreException ex) { return ToError(ex); }
    }

    [HttpGet("{taskId}/deliverables")]
    public async Task<ActionResult<TaskDeliverySnapshot>> Deliverables(string workspaceId, string taskId,
        [FromQuery] bool includePosts = true, CancellationToken ct = default)
    {
        if (ResolveAuthorId() is not { Length: > 0 } actor) return Forbid();
        try
        {
            var result = await new TaskDeliveryReader(_dbFactory, _inbox).ReadAsync(workspaceId, taskId, actor,
                User.IsInRole("admin"), includePosts, ct);
            return Ok(result.Posts == null ? result :
                result with { Posts = await WithAuthorsAsync(workspaceId, result.Posts, ct) });
        }
        catch (TaskStoreException ex) { return ToError(ex); }
    }

    [HttpGet("{taskId}/history")]
    public async Task<IActionResult> History(string workspaceId, string taskId, CancellationToken ct)
    {
        if (await _store.GetTaskAsync(workspaceId, taskId, ct) == null) return NotFound();
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var rows = await TaskWatchFeed.ReadEventsAsync(db, workspaceId, db.TaskEvents
            .Where(e => e.WorkspaceId == workspaceId && e.TaskId == taskId)
            .OrderByDescending(e => e.Sequence), ct);
        var events = rows.Select(e => new
        {
            e.EventId, e.CreatedAtUtc, e.AgentId, e.ActorId, e.ActorName, e.DecisionCode,
            Kind = TaskWireMaps.EventTypeToString(e.EventType), Changes = TaskEventEntity.ReadChanges(e.DetailJson)
        });
        var assignments = await db.TaskAssignmentAttempts.AsNoTracking()
            .Where(a => a.WorkspaceId == workspaceId && a.TaskId == taskId)
            .OrderByDescending(a => a.AttemptNumber)
            .Select(a => new { a.AttemptId, a.AttemptNumber, a.AgentId, a.CreatedAtUtc, a.ReleasedAtUtc, Status = a.Status.ToString() })
            .ToListAsync(ct);
        var rounds = await (from b in db.TaskExecutionBindings
            join a in db.TaskAssignmentAttempts on b.AssignmentId equals a.AttemptId
            where a.WorkspaceId == workspaceId && a.TaskId == taskId && b.TaskId == taskId
            orderby b.Id descending
            select new { b.AssignmentId, b.ExecutionId, b.StartedAtUtc, b.BoundAtUtc, b.Worktree, b.Branch }).ToListAsync(ct);
        var workflow = await db.Database.SqlQuery<WorkflowActivity>($"""
            SELECT e.event_id EventId, e.run_id RunId, e.node_id NodeId, e.actor Actor,
                e.summary Summary, e.occurred_at Occurred, r.title Title
            FROM pipeline_events e JOIN pipeline_runs r USING(run_id)
            WHERE r.workspace_id={workspaceId} AND r.task_id={taskId}
            ORDER BY e.occurred_at DESC, e.sequence DESC
            """).ToListAsync(ct);
        var checks = await (from b in db.TaskGoalBindings
            join g in db.GoalRuns on b.GoalRunId equals g.GoalRunId
            join checkRecord in db.GoalCheckRecords on g.GoalRunId equals checkRecord.GoalRunId
            where b.WorkspaceId == workspaceId && g.WorkspaceId == workspaceId && b.TaskId == taskId
            select new { checkRecord.CheckRecordId, checkRecord.CriterionId, checkRecord.UpdatedAtUtc, checkRecord.Status,
                checkRecord.IterationNo, checkRecord.FailureCode }).ToListAsync(ct);
        return Ok(new { events, assignments, rounds, workflow, checks });
    }

    private sealed record WorkflowActivity(string EventId, string RunId, string? NodeId, string Actor,
        string Summary, long Occurred, string Title);

    [HttpPost("{taskId}/discussion")]
    [RequireWorkspaceCapability(WorkspaceCapability.IssueComment)]
    [RequestSizeLimit(TaskDiscussionService.MaxBytes + 256 * 1024)]
    public async Task<ActionResult<TaskPost>> PublishPost(
        string workspaceId, string taskId, [FromForm] TaskPostForm form,
        [FromServices] WorkspaceRoomParticipantProvider participants, CancellationToken ct)
    {
        if (HttpContext.Features.Get<AuthorizedWorkspace>() is { } grant && !grant.Allows(WorkspaceCapability.TaskWrite))
        {
            if (form.Mention != null || form.Deliverable ||
                form.File != null && !grant.Allows(WorkspaceCapability.AttachmentUpload)) return Forbid();
            var card = await _store.GetTaskAsync(workspaceId, taskId, ct);
            if (card == null || card.WorkItemKind == WorkItemKind.Task) return Forbid();
        }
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
            var post = await new TaskDiscussionService(_dbFactory).WriteAsync(workspaceId, taskId,
                TaskCommentAuthorKind.User, ResolveAuthorId(), draft, ct);
            return Ok((await WithAuthorsAsync(workspaceId, [post], ct))[0]);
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
