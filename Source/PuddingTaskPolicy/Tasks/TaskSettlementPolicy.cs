using PuddingCode.Tasks;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Services.Tasks;

/// <summary>Decide only from the facts rechecked in the writer transaction.</summary>
internal sealed record TaskSettlementDecision(WorkspaceTaskStatus Status, AssignmentAttemptStatus AttemptStatus,
    TaskEventType EventType, string Action, string Code, string? Reason = null);

internal static class TaskSettlementPolicy
{
    internal static TaskSettlementDecision? Decide(WorkspaceTaskStatus status, bool ownerReplied,
        bool hasCompletedEvent, string runId, string? runStatus)
    {
        if (ownerReplied)
            return new(WorkspaceTaskStatus.NeedsReview, AssignmentAttemptStatus.Completed, TaskEventType.TaskUpdated,
                "owner_reply_ready", "owner_reply_ready");

        // Historical ownership repair cannot mint a new acceptance event.
        if (status == WorkspaceTaskStatus.Completed)
            return new(status, runStatus == "succeeded" ? AssignmentAttemptStatus.Completed : AssignmentAttemptStatus.Failed,
                TaskEventType.TaskUpdated, "facts_reconciled", !hasCompletedEvent ? "historical_acceptance_unverified"
                    : runStatus == "succeeded" ? "settlement_facts_idempotent" : "execution_terminal_mismatch");

        if (runStatus == "succeeded")
            return TaskStateMachine.CanTransition(status, WorkspaceTaskStatus.Blocked)
                ? new(WorkspaceTaskStatus.Blocked, AssignmentAttemptStatus.Failed, TaskEventType.TaskBlocked,
                    "blocked", "execution_terminal_without_task_settlement",
                    $"Execution run '{runId}' succeeded, but the task was never settled with an evidence-bearing disposition.")
                : null;

        var code = $"execution_run_{runStatus}";
        var reason = $"Execution run '{runId}' ended as '{runStatus}' before the task settled.";
        if (TaskStateMachine.CanTransition(status, WorkspaceTaskStatus.Failed))
            return new(WorkspaceTaskStatus.Failed, AssignmentAttemptStatus.Failed, TaskEventType.TaskFailed, "failed", code, reason);
        return TaskStateMachine.CanTransition(status, WorkspaceTaskStatus.Blocked)
            ? new(WorkspaceTaskStatus.Blocked, AssignmentAttemptStatus.Failed, TaskEventType.TaskBlocked, "blocked", code, reason)
            : null;
    }
}
