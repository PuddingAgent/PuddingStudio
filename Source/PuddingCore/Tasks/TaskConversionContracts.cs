namespace PuddingCode.Tasks;

/// <summary>
/// WM-1: 问题单转缺陷 / 需求链契约。
/// <para>
/// 「问题（issue）」查明后一键转为正式「缺陷（defect）」或「需求（requirement）」单：
/// 新建一张目标类型单据（继承标题 / 描述 / 优先级 / 模块 / 排期），并把源问题单的
/// <see cref="WorkspaceTask.Resolution"/> 置为 <see cref="TaskResolution.Converted"/>、
/// <see cref="WorkspaceTask.ConvertedToTaskId"/> 记为新建的目标单 ID（跳转链接）。
/// </para>
/// </summary>
public sealed record ConvertIssueRequest
{
    public string? AcceptanceCriteria { get; init; }
    /// <summary>仅开发分诊入口使用，与转单在同一事务内立项。</summary>
    public bool AcceptTriage { get; init; }
    public string? TriageReason { get; init; }
    public string? ModuleId { get; init; }
    public string? DispatchPolicyTemplateId { get; init; }

    /// <summary>所属工作区 ID。</summary>
    public required string WorkspaceId { get; init; }

    /// <summary>源问题单任务 ID（必须是 issue）。</summary>
    public required string TaskId { get; init; }

    /// <summary>目标单据类型（仅 Defect / Requirement）。</summary>
    public required WorkItemKind TargetKind { get; init; }

    /// <summary>目标单据标题；null/空 = 继承源问题单标题。</summary>
    public string? Title { get; init; }

    /// <summary>目标单据描述；null = 继承源问题单描述。</summary>
    public string? Description { get; init; }

    /// <summary>目标单据优先级；null = 继承源问题单优先级。</summary>
    public TaskPriority? Priority { get; init; }

    /// <summary>操作者（写入目标单 CreatedBy/UpdatedBy 与源单 UpdatedBy）。</summary>
    public string? ActorId { get; init; }

    /// <summary>源问题单期望版本（可选 CAS）；不匹配 → task.version_conflict 409。</summary>
    public int? ExpectedVersion { get; init; }
}

/// <summary>问题转缺陷 / 需求的结果：源问题单（已标记 converted）+ 新建的目标单。</summary>
public sealed record ConvertIssueResult
{
    /// <summary>转化后的源问题单（Resolution=Converted，ConvertedToTaskId=目标 ID）。</summary>
    public required WorkspaceTask Source { get; init; }

    /// <summary>新建的目标单据（defect / requirement）。</summary>
    public required WorkspaceTask Target { get; init; }
}

/// <summary>问题转缺陷 / 需求链规则（纯函数校验，独立单测）。</summary>
public static class TaskConversionRules
{
    /// <summary>目标类型是否合法（仅 defect / requirement）。</summary>
    public static bool IsConvertibleTarget(WorkItemKind kind)
        => kind is WorkItemKind.Defect or WorkItemKind.Requirement;

    /// <summary>
    /// 校验一次转化：源单必须是 issue；目标必须是 defect / requirement；已转化过的问题单不可重复转化。
    /// 违反分别抛 policy.invalid（422）与 task.state_conflict（409）。
    /// </summary>
    public static void ValidateConvert(WorkspaceTask source, WorkItemKind targetKind)
    {
        ArgumentNullException.ThrowIfNull(source);

        if (source.WorkItemKind != WorkItemKind.Issue)
        {
            throw new TaskStoreException(
                TaskErrorCode.PolicyInvalid,
                $"Only issue tasks can be converted; task '{source.TaskId}' has kind '{source.WorkItemKind}'.",
                source.TaskId);
        }

        if (!IsConvertibleTarget(targetKind))
        {
            throw new TaskStoreException(
                TaskErrorCode.PolicyInvalid,
                $"Convert target must be Defect or Requirement; got '{targetKind}'.",
                source.TaskId);
        }

        if (!TaskStateMachine.TryApplyCommand(source.Status, TaskCommand.Update, out _))
        {
            throw new TaskStoreException(
                TaskErrorCode.TaskInvalidTransition,
                $"Issue '{source.TaskId}' in terminal status '{source.Status}' cannot be converted.",
                source.TaskId);
        }

        if (!string.IsNullOrWhiteSpace(source.ConvertedToTaskId) || source.Resolution == TaskResolution.Converted)
        {
            throw new TaskStoreException(
                TaskErrorCode.TaskStateConflict,
                $"Issue '{source.TaskId}' was already converted to '{source.ConvertedToTaskId}'.",
                source.TaskId);
        }
    }
}

/// <summary>问题转缺陷 / 需求链服务（实现见 PuddingPlatform 的 TaskConversionService）。</summary>
public interface ITaskConversionService
{
    /// <summary>
    /// 把 issue 转为 defect / requirement：新建目标单 → 源问题单标 converted 并记录 ConvertedToTaskId。
    /// 校验失败抛 <see cref="TaskStoreException"/>（task.not_found / policy.invalid / task.state_conflict / task.version_conflict）。
    /// </summary>
    Task<ConvertIssueResult> ConvertIssueAsync(ConvertIssueRequest request, CancellationToken ct = default);

    /// <summary>反向跳转：目标单是由哪张问题单转化而来（无则 null）。</summary>
    Task<string?> FindConvertedFromAsync(string workspaceId, string targetTaskId, CancellationToken ct = default);
}
