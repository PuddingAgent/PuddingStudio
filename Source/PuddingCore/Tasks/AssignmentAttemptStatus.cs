namespace PuddingPlatform.Data.Entities;

/// <summary>
/// Assignment Attempt 状态（task_assignment_attempts.status，枚举存 int）。
/// 与 TB-01 冻结的 <c>PuddingCode.Tasks.AssignmentStatus</c>（Assigned/Accepted/Completed/Rejected）
/// 严格区分：这是 TB-03 建表所用的 Attempt 状态全集。
/// TB-03 只负责创建 <see cref="Reserved"/>；Assigned/InProgress/Completed/Failed/Rejected/Cancelled
/// 由 TB-05/TB-06（Assignment 打通 + task_* 工具）推进。wire 值待定，未知值 fail-closed。
/// </summary>
public enum AssignmentAttemptStatus
{
    /// <summary>已保留（调度器短暂持久所有权）。</summary>
    Reserved,

    /// <summary>已分配。</summary>
    Assigned,

    /// <summary>进行中。</summary>
    InProgress,

    /// <summary>已完成（终态）。</summary>
    Completed,

    /// <summary>已失败（终态）。</summary>
    Failed,

    /// <summary>已拒绝（终态）。</summary>
    Rejected,

    /// <summary>已取消（终态）。</summary>
    Cancelled
}
