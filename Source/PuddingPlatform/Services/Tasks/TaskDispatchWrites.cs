using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Services.Tasks;

/// <summary>Manual and automatic assignments use the caller's DbContext and commit with its events.</summary>
internal static class TaskDispatchWrites
{
    internal static async Task ReserveDispatchAsync(PlatformDbContext db, WorkspaceTaskEntity task,
        string assignmentId, string agentId, DateTimeOffset now, string? windowDecision, CancellationToken ct,
        string? launchInstruction = null)
    {
        if (!TaskTriage.CanDispatch(task)) throw TaskTriage.Required(task.TaskId);
        var last = await db.TaskAssignmentAttempts.Where(a => a.TaskId == task.TaskId)
            .MaxAsync(a => (int?)a.AttemptNumber, ct) ?? 0;
        db.TaskAssignmentAttempts.Add(new()
        {
            AttemptId = assignmentId, TaskId = task.TaskId, WorkspaceId = task.WorkspaceId,
            AgentId = agentId, AttemptNumber = last + 1, Status = AssignmentAttemptStatus.Reserved,
            WindowDecision = windowDecision, CreatedAtUtc = now, UpdatedAtUtc = now
        });
        task.ActiveAssignmentId = assignmentId;
        EnqueueDispatch(db, task, assignmentId, agentId, now, launchInstruction: launchInstruction);
    }

    internal static void EnqueueDispatch(PlatformDbContext db, WorkspaceTaskEntity entity, string assignmentId,
        string agentId, DateTimeOffset now, string? ticket = null, string? launchInstruction = null)
    {
        var taskId = entity.TaskId;
        var workspaceId = entity.WorkspaceId;
        var idempotencyKey = TaskDispatchIds.BuildIdempotencyKey(taskId, assignmentId);
        var envelope = new TaskInstructionEnvelope
        {
            IdempotencyKey = idempotencyKey,
            WorkspaceId = workspaceId,
            TaskId = taskId,
            DisplayKey = entity.DisplayKey,
            AssignmentId = assignmentId,
            AgentId = agentId,
            Origin = TaskInstructionEnvelope.OriginTaskManual,
            Priority = TaskWireMaps.PriorityToString(entity.Priority),
            ExecutionWindow = TaskWireMaps.ExecutionWindowToString(entity.ExecutionWindow),
            Title = entity.Title,
            Description = launchInstruction != null ? $"{entity.Description}\n\n{launchInstruction}" :
                ticket == null ? entity.Description : $"{entity.Description}\n自动验收退回单\n{ticket}",
            AcceptanceCriteria = entity.AcceptanceCriteria,
        };
        db.TaskDispatchOutbox.Add(new TaskDispatchOutboxEntity
        {
            IdempotencyKey = idempotencyKey,
            WorkspaceId = workspaceId,
            TaskId = taskId,
            AssignmentId = assignmentId,
            AgentId = agentId,
            Origin = TaskInstructionEnvelope.OriginTaskManual,
            EnvelopePayload = TaskDispatchSerialization.Serialize(envelope),
            Status = TaskDispatchOutboxStatuses.Pending,
            AttemptCount = 0,
            CreatedAtUtc = now,
        });
    }
}
