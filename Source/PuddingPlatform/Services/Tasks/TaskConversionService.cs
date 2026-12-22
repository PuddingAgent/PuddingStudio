using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Data;

namespace PuddingPlatform.Services.Tasks;

/// <summary>
/// WM-1: 问题单转缺陷 / 需求链实现（<see cref="ITaskConversionService"/>）。
/// <para>
/// 流程：读源问题单 → <see cref="TaskConversionRules.ValidateConvert"/> 校验 →
/// 新建目标单（defect / requirement，继承标题 / 描述 / 优先级 / 模块 / 排期）→
/// 源问题单置 resolution=converted、converted_to_task_id=目标单 ID（CAS 更新）。
/// </para>
/// <para>
/// 并发说明：源单走乐观并发（<see cref="UpdateTaskRequest.ExpectedVersion"/>），
/// 两个并发转化至多一个成功，失败方收到 task.version_conflict 409（失败方可能已建出目标单，
/// 由调用方决定是否清理；本服务不复用同一目标单）。
/// </para>
/// </summary>
public sealed class TaskConversionService(
    ITaskStore store,
    IDbContextFactory<PlatformDbContext> dbFactory) : ITaskConversionService
{
    /// <inheritdoc />
    public async Task<ConvertIssueResult> ConvertIssueAsync(
        ConvertIssueRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var source = await store.GetTaskAsync(request.WorkspaceId, request.TaskId, ct);
        if (source is null)
        {
            throw new TaskStoreException(
                TaskErrorCode.TaskNotFound,
                $"Task '{request.TaskId}' not found in workspace '{request.WorkspaceId}'.",
                request.TaskId);
        }

        if (request.ExpectedVersion.HasValue && request.ExpectedVersion.Value != source.Version)
        {
            throw new TaskStoreException(
                TaskErrorCode.TaskVersionConflict,
                $"Task '{source.TaskId}' version {source.Version} does not match expected {request.ExpectedVersion.Value}.",
                source.TaskId,
                request.ExpectedVersion,
                source.Version);
        }

        TaskConversionRules.ValidateConvert(source, request.TargetKind);

        var target = await store.CreateTaskAsync(new CreateTaskRequest
        {
            WorkspaceId = source.WorkspaceId,
            Title = string.IsNullOrWhiteSpace(request.Title) ? source.Title : request.Title.Trim(),
            Description = request.Description ?? source.Description,
            Priority = request.Priority ?? source.Priority,
            ExecutionWindow = source.ExecutionWindow,
            WorkItemKind = request.TargetKind,
            ModuleId = source.ModuleId,
            MilestoneId = source.MilestoneId,
            TaskType = source.TaskType,
            Origin = TaskOrigin.Manual,
            CreatedBy = request.ActorId,
            UpdatedBy = request.ActorId,
        }, ct);

        var updated = await store.UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = source.TaskId,
            ExpectedVersion = source.Version,
            Resolution = TaskResolution.Converted,
            ConvertedToTaskId = target.TaskId,
            UpdatedBy = request.ActorId,
        }, ct);

        return new ConvertIssueResult
        {
            Source = updated,
            Target = target,
        };
    }

    /// <inheritdoc />
    public async Task<string?> FindConvertedFromAsync(
        string workspaceId,
        string targetTaskId,
        CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.WorkspaceTasks.AsNoTracking()
            .Where(t => t.WorkspaceId == workspaceId && t.ConvertedToTaskId == targetTaskId)
            .Select(t => t.TaskId)
            .FirstOrDefaultAsync(ct);
    }
}
