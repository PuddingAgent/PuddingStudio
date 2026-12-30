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
/// 并发与原子性说明：源单走乐观并发（<see cref="UpdateTaskRequest.ExpectedVersion"/>），
/// 两个并发转化至多一个成功，失败方收到 task.version_conflict 409。因 ITaskStore 的
/// CreateTaskAsync 与 UpdateTaskAsync 各自独立事务提交，若源单 CAS 更新失败，本服务会
/// best-effort 调用 <see cref="ITaskStore.HardDeleteTaskAsync"/> 补偿删除新建的孤儿目标单
/// （已知限制：若进程在两事务之间崩溃或补偿删除自身失败，仍可能残留目标单，需由调用方按需清理）。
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

        var draft = new CreateTaskRequest
        {
            WorkspaceId = source.WorkspaceId,
            Title = string.IsNullOrWhiteSpace(request.Title) ? source.Title : request.Title.Trim(),
            Description = request.Description ?? source.Description,
            AcceptanceCriteria = request.AcceptanceCriteria ?? source.AcceptanceCriteria,
            Priority = request.Priority ?? source.Priority,
            ExecutionWindow = source.ExecutionWindow,
            WorkItemKind = request.TargetKind,
            ModuleId = request.ModuleId ?? source.ModuleId,
            DispatchPolicyTemplateId = request.DispatchPolicyTemplateId,
            ReporterUserId = source.ReporterUserId,
            FoundInReleaseId = source.FoundInReleaseId,
            FoundInArtifactId = source.FoundInArtifactId,
            DefectSeverity = request.TargetKind == WorkItemKind.Defect ? source.DefectSeverity : null,
            MilestoneId = source.MilestoneId,
            TaskType = source.TaskType,
            Origin = TaskOrigin.Manual,
            CreatedBy = request.ActorId,
            UpdatedBy = request.ActorId,

        };
        if (request.AcceptTriage)
        {
            var (accepted, targetCard) = await TaskCommandService.DecideTriageAsync(dbFactory, source.WorkspaceId,
                source.TaskId, source.Version, request.ActorId, "accept", request.TriageReason, request.Priority, request.ModuleId,
                null, draft, ct, request.AcceptanceCriteria);
            return new ConvertIssueResult { Source = accepted, Target = targetCard! };
        }
        if (source.TriageState != TaskTriage.Accepted) throw TaskTriage.Required(source.TaskId);
        var target = await store.CreateTaskAsync(draft, ct);

        WorkspaceTask updated;
        try
        {
            updated = await store.UpdateTaskAsync(new UpdateTaskRequest
            {
                TaskId = source.TaskId,
                ExpectedVersion = source.Version,
                Resolution = TaskResolution.Converted,
                ConvertedToTaskId = target.TaskId,
                UpdatedBy = request.ActorId,
            }, ct);
        }
        catch
        {
            // best-effort 补偿删除新建的孤儿目标单，避免掩盖原始异常。
            try
            {
                await store.HardDeleteTaskAsync(source.WorkspaceId, target.TaskId, CancellationToken.None);
            }
            catch
            {
                // 补偿失败仅记录为已知限制（见类注释），保留原始异常上抛。
            }

            throw;
        }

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
