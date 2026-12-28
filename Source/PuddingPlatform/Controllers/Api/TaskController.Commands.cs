using Microsoft.AspNetCore.Mvc;
using PuddingCode.Tasks;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatform.Controllers.Api;

public partial class TaskController
{
    /// <summary>POST /tasks/{taskId}/assign — 指派（Ready→Reserved，建 Assignment）。</summary>
    [HttpPost("{taskId}/assign")]
    public Task<ActionResult<TaskDto>> Assign(
        string workspaceId,
        string taskId,
        [FromBody] AssignDto dto,
        CancellationToken ct = default)
        => ApplyCommandAsync(workspaceId, taskId, TaskCommand.Assign, dto.ExpectedVersion, dto.AgentId, null, null, ct);

    /// <summary>POST /tasks/{taskId}/run-now — 立即执行（Ready/Deferred→Reserved，建 Assignment）。</summary>
    [HttpPost("{taskId}/run-now")]
    public Task<ActionResult<TaskDto>> RunNow(
        string workspaceId,
        string taskId,
        [FromBody] RunNowDto dto,
        CancellationToken ct = default)
        => ApplyCommandAsync(workspaceId, taskId, TaskCommand.RunNow, dto.ExpectedVersion, dto.AgentId, dto.WindowDecision, null, ct);

    /// <summary>关闭任务，保留讨论和执行历史，不写入完成事实。</summary>
    [HttpPost("{taskId}/close")]
    public async Task<ActionResult<TaskDto>> Close(
        string workspaceId,
        string taskId,
        [FromBody] CommandDto dto,
        CancellationToken ct = default)
    {
        if (!await CanWriteTaskAsync(workspaceId, ct)) return Forbid();
        return await ApplyCommandAsync(workspaceId, taskId, TaskCommand.Close, dto.ExpectedVersion, null, null, dto.Reason, ct);
    }

    [HttpPost("{taskId}/complete-todo")]
    public Task<ActionResult<TaskDto>> CompleteTodo(string workspaceId, string taskId,
        [FromBody] CommandDto dto, CancellationToken ct = default)
        => ApplyTodoAsync(workspaceId, taskId, dto.ExpectedVersion, false, ct);

    [HttpPost("{taskId}/undo-complete-todo")]
    public Task<ActionResult<TaskDto>> UndoCompleteTodo(string workspaceId, string taskId,
        [FromBody] CommandDto dto, CancellationToken ct = default)
        => ApplyTodoAsync(workspaceId, taskId, dto.ExpectedVersion, true, ct);

    private async Task<ActionResult<TaskDto>> ApplyTodoAsync(string workspaceId, string taskId,
        int version, bool undo, CancellationToken ct)
    {
        if (!await CanWriteTaskAsync(workspaceId, ct)) return Forbid();
        try
        {
            var task = await _commands.CompleteTodoAsync(workspaceId, taskId, version, ResolveAuthorId(), ct, undo);
            return Ok(await ToDtoAsync(task, ct));
        }
        catch (TaskConclusionGate.TodoRejected ex)
        {
            return Conflict(new TaskErrorResponse { Code = ex.Code, Message = ex.Message, TraceId = HttpContext.TraceIdentifier });
        }
        catch (TaskStoreException ex) { return ToError(ex); }
    }

    /// <summary>停止执行，确认退出后释放占用并保留任务。</summary>
    [HttpPost("{taskId}/stop-execution")]
    public async Task<ActionResult<TaskDto>> StopExecution(string workspaceId, string taskId,
        [FromBody] CommandDto dto, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ResolveAuthorId())) return Forbid();
        try
        {
            var task = await _commands.StopAsync(workspaceId, taskId, dto.ExpectedVersion, ResolveAuthorId(), ct);
            return Ok(await ToDtoAsync(task, ct));
        }
        catch (TaskStoreException ex) { return ToError(ex); }
    }

    [HttpPost("{taskId}/cancel")]
    public Task<ActionResult<TaskDto>> Cancel(
        string workspaceId,
        string taskId,
        [FromBody] CommandDto dto,
        CancellationToken ct = default)
        => ApplyCommandAsync(workspaceId, taskId, TaskCommand.Cancel, dto.ExpectedVersion, null, null, dto.Reason, ct);

    /// <summary>POST /tasks/{taskId}/reopen — 重开（Failed→Ready 或 Closed→Backlog）。</summary>
    [HttpPost("{taskId}/reopen")]
    public Task<ActionResult<TaskDto>> Reopen(
        string workspaceId,
        string taskId,
        [FromBody] CommandDto dto,
        CancellationToken ct = default)
        => ApplyCommandAsync(workspaceId, taskId, TaskCommand.Reopen, dto.ExpectedVersion, null, null, dto.Reason, ct);

    /// <summary>POST /tasks/{taskId}/archive — 归档（Completed/Cancelled/Closed/Failed→Archived）。</summary>
    [HttpPost("{taskId}/archive")]
    public Task<ActionResult<TaskDto>> Archive(
        string workspaceId,
        string taskId,
        [FromBody] CommandDto dto,
        CancellationToken ct = default)
        => ApplyCommandAsync(workspaceId, taskId, TaskCommand.Archive, dto.ExpectedVersion, null, null, dto.Reason, ct);

    /// <summary>POST /tasks/{taskId}/mark-failed — 标记失败。</summary>
    [HttpPost("{taskId}/mark-failed")]
    public Task<ActionResult<TaskDto>> MarkFailed(
        string workspaceId,
        string taskId,
        [FromBody] CommandDto dto,
        CancellationToken ct = default)
        => ApplyCommandAsync(workspaceId, taskId, TaskCommand.MarkFailed, dto.ExpectedVersion, null, null, dto.Reason, ct);

    /// <summary>POST /tasks/{taskId}/resume — 恢复（Blocked/NeedsReview→Ready）。</summary>
    [HttpPost("{taskId}/resume")]
    public Task<ActionResult<TaskDto>> Resume(
        string workspaceId,
        string taskId,
        [FromBody] CommandDto dto,
        CancellationToken ct = default)
        => ApplyCommandAsync(workspaceId, taskId, TaskCommand.Resume, dto.ExpectedVersion, null, null, dto.Reason, ct);

    /// <summary>POST /tasks/{taskId}/requeue — 重新排队（Deferred/Ready→Ready）。</summary>
    [HttpPost("{taskId}/requeue")]
    public Task<ActionResult<TaskDto>> Requeue(
        string workspaceId,
        string taskId,
        [FromBody] CommandDto dto,
        CancellationToken ct = default)
        => ApplyCommandAsync(workspaceId, taskId, TaskCommand.Requeue, dto.ExpectedVersion, null, null, dto.Reason, ct);

    private async Task<ActionResult<TaskDto>> ApplyCommandAsync(
        string workspaceId,
        string taskId,
        TaskCommand command,
        int expectedVersion,
        string? agentId,
        string? windowDecision,
        string? reason,
        CancellationToken ct)
    {
        try
        {
            var result = await _commands.ApplyCommandAsync(
                workspaceId, taskId, command, expectedVersion, agentId, windowDecision, reason, ResolveAuthorId(), ct);
            return Ok(await ToDtoAsync(result, ct));
        }
        catch (TaskStoreException ex)
        {
            return ToError(ex);
        }
    }
}
