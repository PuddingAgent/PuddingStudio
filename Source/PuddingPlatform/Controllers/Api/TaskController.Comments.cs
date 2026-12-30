using PuddingPlatform.Services;
using Microsoft.AspNetCore.Mvc;
using PuddingCode.Tasks;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatform.Controllers.Api;

public partial class TaskController
{
    /// <summary>GET /api/workspaces/{workspaceId}/tasks/{taskId}/comments — 按创建时间升序。</summary>
    [HttpGet("{taskId}/comments")]
    public async Task<ActionResult<IReadOnlyList<TaskCommentDto>>> ListComments(
        string workspaceId,
        string taskId,
        CancellationToken ct = default)
    {
        try
        {
            var task = await _store.GetTaskAsync(workspaceId, taskId, ct);
            if (task is null)
            {
                throw new TaskStoreException(
                    TaskErrorCode.TaskNotFound,
                    $"Task '{taskId}' not found.",
                    taskId);
            }

            var comments = await _store.ListCommentsAsync(workspaceId, taskId, ct);
            return Ok(comments.Select(ToCommentDto).ToList());
        }
        catch (TaskStoreException ex)
        {
            return ToError(ex);
        }
    }

    /// <summary>POST /api/workspaces/{workspaceId}/tasks/{taskId}/comments — 新增评论/备注。</summary>
    [HttpPost("{taskId}/comments")]
    [RequireWorkspaceCapability(WorkspaceCapability.IssueComment)]
    public async Task<ActionResult<TaskCommentDto>> AddComment(
        string workspaceId,
        string taskId,
        [FromBody] CreateTaskCommentDto dto,
        CancellationToken ct = default)
    {
        try
        {
            var task = await _store.GetTaskAsync(workspaceId, taskId, ct);
            if (task is null)
            {
                throw new TaskStoreException(
                    TaskErrorCode.TaskNotFound,
                    $"Task '{taskId}' not found.",
                    taskId);
            }

            if (HttpContext.Features.Get<AuthorizedWorkspace>() is { } grant && !grant.Allows(WorkspaceCapability.TaskWrite)
                && task.WorkItemKind == WorkItemKind.Task) return Forbid();

            // The authenticated browser cannot impersonate a participant. Agents post through their own identities.
            var authorKind = TaskCommentAuthorKind.User;
            var authorId = ResolveAuthorId();

            var comment = await _store.AddCommentAsync(
                workspaceId, taskId, authorKind, authorId, dto.Content, ct);

            return Ok(ToCommentDto(comment));
        }
        catch (TaskStoreException ex)
        {
            return ToError(ex);
        }
    }

    private static TaskCommentDto ToCommentDto(TaskComment c) => new()
    {
        CommentId = c.CommentId,
        TaskId = c.TaskId,
        WorkspaceId = c.WorkspaceId,
        AuthorKind = TaskWireMaps.CommentAuthorKindToString(c.AuthorKind),
        AuthorId = c.AuthorId,
        Content = c.Content,
        CreatedAtUtc = c.CreatedAtUtc,
    };
}
