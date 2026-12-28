using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PuddingCode.Pipelines;
using PuddingCode.Tasks;
using PuddingPipelinePolicy.Contracts;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Pipelines;

namespace PuddingPlatform.Services.Tasks;

public sealed record TaskExecutionInfo(string? AgentId, DateTimeOffset StartedAtUtc, string? Worktree,
    string? Branch, string? RunId, string? NodeId = null, string? Step = null, bool Verifying = false);

public sealed record TaskOwnerReply(string AssignmentId, string AgentId, DateTimeOffset StartedAtUtc,
    DateTimeOffset CompletedAtUtc);

/// <summary>Display facts only. Never use the bucket to authorize a state transition.</summary>
public sealed record TaskExecutionView(string BoardBucket, bool IsComplete, string? AssignedPendingAgent,
    IReadOnlyList<TaskExecutionInfo> ActiveExecutions, TaskExecutionInfo? LastExecution, bool HasWaitingRequest,
    TaskOwnerReply? OwnerReply = null);

internal sealed class TaskExecutionViewReader(IDbContextFactory<PlatformDbContext> factory,
    SqliteTaskPipelineService? pipelines, TimeSpan stallThreshold, ILogger? logger)
{
    // Use the same assignment and attempt fences as the writers. A session by itself is not a binding.
    private sealed record Assignment(string TaskId, string AssignmentId, string AgentId,
        int AttemptNumber, string? DeliveryId, string? MessageId, AssignmentAttemptStatus State, DateTimeOffset AssignedAt, DateTimeOffset? ReleasedAt,
        DateTimeOffset? AcceptedAt, string? Worktree, string? Branch, string? DeliveryStatus,
        long? DeliveryLease, string? DeliveryOwner, string? ExecutionId, string? OutboxStatus, string? GoalStatus,
        string? CommandStatus, string? RunId, string? RunStatus, long? Started, long? LeaseUntil);

    private sealed record Node(string TaskId, string RunId, TaskPipelineRunStatus Phase, long Created,
        string NodeId, string Title, int Attempt, PipelineNodeLifecycleStatus State, long? Started,
        long? Finished, string? Worktree, string? Branch, string? AgentId, string? CommandStatus,
        string? RunStatus, long? LeaseUntil, long? TurnStarted);

    internal async Task<Dictionary<string, TaskExecutionView>> ReadAsync(
        IReadOnlyList<WorkspaceTask> tasks, CancellationToken ct)
    {
        if (tasks.Count == 0) return [];
        await using var db = await factory.CreateDbContextAsync(ct);
        return await ReadAsync(db, tasks, ct);
    }

    internal async Task<Dictionary<string, TaskExecutionView>> ReadAsync(
        PlatformDbContext db, IReadOnlyList<WorkspaceTask> tasks, CancellationToken ct)
    {
        if (tasks.Count == 0) return [];
        var workspace = tasks[0].WorkspaceId;
        var ids = JsonSerializer.Serialize(tasks.Select(t => t.TaskId));
        List<Assignment> assignments = [];
        List<Node> nodes = [];
        Dictionary<string, TaskOwnerTurn.Proof> replies = [];
        var complete = true;
        try
        {
            assignments = await db.Database.SqlQuery<Assignment>($"""
                SELECT a.task_id TaskId, a.attempt_id AssignmentId, a.agent_id AgentId, a.status State,
                    a.attempt_number AttemptNumber, d.delivery_id DeliveryId, d.message_id MessageId,
                    coalesce(a.active_at_utc,a.created_at_utc) AssignedAt, a.released_at_utc ReleasedAt,
                    coalesce(b.started_at_utc, (SELECT e.created_at_utc FROM task_events e
                        WHERE e.task_id=a.task_id AND e.workspace_id=a.workspace_id AND e.assignment_id=a.attempt_id
                            AND e.event_type={(int)TaskEventType.TaskAccepted} ORDER BY e.sequence LIMIT 1)) AcceptedAt,
                    b.worktree Worktree, b.branch Branch, b.execution_id ExecutionId,
                    d.status DeliveryStatus, d.lease_until DeliveryLease, d.claimed_by_execution_id DeliveryOwner,
                    o.status OutboxStatus, g.status GoalStatus, c.status CommandStatus,
                    x.run_id RunId, x.status RunStatus, x.started_at Started, CASE WHEN x.completed_at IS NULL THEN x.lease_until END LeaseUntil
                FROM task_assignment_attempts a
                LEFT JOIN task_execution_bindings b ON b.task_id=a.task_id AND b.assignment_id=a.attempt_id
                LEFT JOIN task_dispatch_outbox o ON o.assignment_id=a.attempt_id AND o.workspace_id=a.workspace_id
                LEFT JOIN message_deliveries d ON d.delivery_id=b.delivery_id AND d.workspace_id=a.workspace_id
                    AND d.target_kind='agent' AND d.target_id=a.agent_id AND d.handling_mode='execute'
                LEFT JOIN task_goal_bindings g ON g.workspace_id=a.workspace_id AND g.task_id=a.task_id
                    AND g.assignment_id=a.attempt_id AND g.agent_instance_id=a.agent_id
                LEFT JOIN chat_execution_commands c ON c.workspace_id=a.workspace_id AND c.agent_instance_id=a.agent_id
                    AND (b.session_id IS NULL OR b.session_id=c.session_id)
                    AND c.command_id=CASE WHEN g.goal_run_id IS NOT NULL THEN
                        (SELECT i.command_id FROM goal_iterations i WHERE i.goal_run_id=g.goal_run_id
                         ORDER BY i.activation_epoch DESC, i.iteration_no DESC LIMIT 1)
                    ELSE coalesce((SELECT command_id FROM execution_runs WHERE run_id=b.execution_id),b.execution_id) END
                LEFT JOIN execution_runs x ON x.command_id=c.command_id AND x.attempt=c.attempt_count
                    AND x.conversation_id=c.session_id
                WHERE a.workspace_id={workspace} AND a.task_id IN (SELECT value FROM json_each({ids}))
                """).ToListAsync(ct);

            var owners = tasks.Where(t => t.PreferredAgentId?.StartsWith("crew.", StringComparison.Ordinal) == true &&
                (t.Status is WorkspaceTaskStatus.NeedsReview or WorkspaceTaskStatus.Assigned ||
                 t.Status == WorkspaceTaskStatus.Blocked && t.BlockerKind == "assignment_execution_missing"))
                .ToDictionary(t => t.TaskId);
            var candidates = assignments.Where(a => owners.ContainsKey(a.TaskId)).GroupBy(a => a.TaskId)
                .Select(group => group.MaxBy(a => a.AttemptNumber)!)
                .Where(a => a.DeliveryId != null && a.DeliveryStatus == "delivered" && a.OutboxStatus == "sent" &&
                    a.GoalStatus == null && a.Worktree == null && a.AgentId == owners[a.TaskId].PreferredAgentId &&
                    a.MessageId == TaskDispatchIds.BuildMessageId(TaskDispatchIds.BuildIdempotencyKey(a.TaskId, a.AssignmentId)) &&
                    (owners[a.TaskId].Status switch
                    {
                        WorkspaceTaskStatus.Assigned => a.State == AssignmentAttemptStatus.Assigned &&
                            owners[a.TaskId].ActiveAssignmentId == a.AssignmentId && a.ReleasedAt == null,
                        WorkspaceTaskStatus.Blocked => a.State == AssignmentAttemptStatus.Failed &&
                            owners[a.TaskId].ActiveAssignmentId == null && a.ReleasedAt != null,
                        _ => a.State == AssignmentAttemptStatus.Completed &&
                            owners[a.TaskId].ActiveAssignmentId == null && a.ReleasedAt != null
                    }))
                .ToArray();
            var facts = await TaskOwnerTurn.RepliesAsync(db, workspace, candidates.Select(a => a.DeliveryId!), ct);
            foreach (var a in candidates)
            {
                if (facts.TryGetValue(a.DeliveryId!, out var reply) && reply.Origin.TaskId == a.TaskId &&
                    reply.Origin.AgentId == a.AgentId && reply.Origin.AssignmentId == a.AssignmentId &&
                    (a.ExecutionId == null || a.ExecutionId == reply.RunId))
                    replies[a.TaskId] = reply;
            }

            // Only the current attempt of each node, including concurrent runs outside the UI's latest 50.
            nodes = await db.Database.SqlQuery<Node>($"""
                SELECT r.task_id TaskId, r.run_id RunId, r.status Phase, r.created_at Created,
                    n.node_id NodeId, n.title Title, n.attempt Attempt, n.status State,
                    a.started_at Started, a.finished_at Finished, n.working_directory_path Worktree,
                    n.git_branch_name Branch, c.agent_instance_id AgentId, c.status CommandStatus,
                    x.status RunStatus, CASE WHEN x.completed_at IS NULL THEN x.lease_until END LeaseUntil, x.started_at TurnStarted
                FROM pipeline_runs r JOIN pipeline_node_runs n USING(run_id)
                LEFT JOIN pipeline_node_attempts a USING(run_id,node_id,attempt)
                LEFT JOIN chat_execution_commands c ON c.id=(
                    SELECT q.id FROM chat_execution_commands q
                    WHERE q.workspace_id=r.workspace_id AND q.session_id=n.sub_session_id
                      AND q.workflow_node_json IS NOT NULL
                      AND json_extract(q.workflow_node_json,'$.Request.RunId')=r.run_id
                      AND json_extract(q.workflow_node_json,'$.Request.Node.NodeId')=n.node_id
                      AND json_extract(q.workflow_node_json,'$.Request.Attempt')=n.attempt
                    ORDER BY q.id DESC LIMIT 1)
                LEFT JOIN execution_runs x ON x.command_id=c.command_id AND x.run_id=c.workflow_started_run_id
                    AND x.attempt=c.attempt_count AND x.conversation_id=c.session_id
                WHERE r.workspace_id={workspace} AND r.task_id IN (SELECT value FROM json_each({ids}))
                """).ToListAsync(ct);
        }
        catch (DbException ex) when (!ct.IsCancellationRequested)
        {
            logger?.LogWarning(ex, "Task execution facts unavailable for {Workspace}", workspace);
            complete = false;
        }

        var byTask = assignments.ToLookup(a => a.TaskId);
        var byNode = nodes.ToLookup(n => n.TaskId);
        var now = DateTimeOffset.UtcNow;
        return tasks.ToDictionary(t => t.TaskId, t => Project(t, byTask[t.TaskId], byNode[t.TaskId], complete, now,
            replies.GetValueOrDefault(t.TaskId)));
    }

    internal static bool Ended(WorkspaceTaskStatus status) =>
        status == WorkspaceTaskStatus.Completed || TaskStateMachine.IsHistoryOnly(status);

    private TaskExecutionView Project(WorkspaceTask task, IEnumerable<Assignment> assignments,
        IEnumerable<Node> nodes, bool complete, DateTimeOffset now, TaskOwnerTurn.Proof? reply)
    {
        var active = new List<TaskExecutionInfo>();
        var ended = Ended(task.Status);
        var waiting = task.Status == WorkspaceTaskStatus.NeedsReview;
        var attention = task.Status is WorkspaceTaskStatus.Blocked or WorkspaceTaskStatus.Failed;
        var queued = task.NextEligibleAtUtc > now;
        string? pending = null;
        TaskExecutionInfo? last = null;
        var nowMs = now.ToUnixTimeMilliseconds();
        void Remember(TaskExecutionInfo info)
        {
            if (info.AgentId != null && (last == null || info.StartedAtUtc > last.StartedAtUtc)) last = info;
        }

        foreach (var a in assignments)
        {
            var started = a.AcceptedAt ?? (a.Started is long ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : (DateTimeOffset?)null);
            var info = started.HasValue ? new TaskExecutionInfo(a.AgentId, started.Value, a.Worktree, a.Branch, a.RunId ?? a.ExecutionId) : null;
            if (info != null) Remember(info);
            if (task.ActiveAssignmentId != a.AssignmentId || a.ReleasedAt != null ||
                a.State is not (AssignmentAttemptStatus.Reserved or AssignmentAttemptStatus.Assigned or AssignmentAttemptStatus.InProgress))
                continue;

            var running = a.CommandStatus == "running" && a.RunStatus == "running"
                && a.Started != null && a.LeaseUntil > nowMs && (a.GoalStatus is null or "active");
            // Legacy direct runtime has no canonical command. Require both an explicit claim and live delivery.
            var direct = a.AcceptedAt != null && a.CommandStatus == null && a.DeliveryStatus == "delivering"
                && a.DeliveryOwner != null && a.DeliveryLease > nowMs
                && (a.ExecutionId == null || a.ExecutionId == a.DeliveryOwner);
            if (info != null && (running || direct))
                active.Add(info);
            else if (a.CommandStatus is "pending" or "leased" || a.DeliveryStatus == "retrying")
                queued = true;
            else if (a.OutboxStatus == "dead" || a.DeliveryStatus is "dead_letter" or "failed" or "cancelled" or "expired"
                || a.CommandStatus is "failed" or "cancelled" or "running" || a.State == AssignmentAttemptStatus.InProgress
                || now - a.AssignedAt > stallThreshold)
                attention = true;
            else if (!ended && a.GoalStatus == null && a.State == AssignmentAttemptStatus.Assigned)
                pending = a.AgentId;
        }

        var newest = nodes.Max(n => (long?)n.Created);
        foreach (var n in nodes)
        {
            var info = n.Started is long ms ? new TaskExecutionInfo(n.AgentId == "workflow-agent" ? null : n.AgentId, DateTimeOffset.FromUnixTimeMilliseconds(ms),
                n.Worktree, n.Branch, n.RunId, n.NodeId, n.Title, n.State == PipelineNodeLifecycleStatus.Verifying) : null;
            if (info != null && n.TurnStarted != null) Remember(info);
            if (n.Phase is TaskPipelineRunStatus.Completed or TaskPipelineRunStatus.Cancelled) continue;
            if (n.Phase == TaskPipelineRunStatus.Failed)
            {
                attention |= n.Created == newest;
                continue;
            }
            waiting |= n.Phase is TaskPipelineRunStatus.AwaitingApproval or TaskPipelineRunStatus.AwaitingHumanInput
                || n.State is PipelineNodeLifecycleStatus.AwaitingStartApproval or PipelineNodeLifecycleStatus.AwaitingHumanInput
                    or PipelineNodeLifecycleStatus.AwaitingHandoffApproval;
            attention |= n.Phase == TaskPipelineRunStatus.Paused || n.State == PipelineNodeLifecycleStatus.Failed;
            if (n.State is not (PipelineNodeLifecycleStatus.Running or PipelineNodeLifecycleStatus.Verifying)) continue;
            var liveTurn = n.CommandStatus == "running" && n.RunStatus == "running" && n.TurnStarted != null && n.LeaseUntil > nowMs;
            if (info != null && n.Finished == null && liveTurn)
                active.Add(info);
            else if (info != null && n.Finished == null && pipelines?.IsExecutingLocally(n.RunId, n.NodeId, n.Attempt) == true)
                active.Add(info with { AgentId = null });
            else if (n.CommandStatus is "pending" or "leased" || (n.CommandStatus == "running" && n.TurnStarted == null && n.RunStatus == null))
                queued = true;
            else
                attention = true;
        }
        attention |= task.Status == WorkspaceTaskStatus.InProgress && !queued;
        if (active.Count != 0 || nodes.Any()) reply = null;
        if (reply != null)
        {
            Remember(new(reply.Origin.AgentId, reply.Reply.StartedAtUtc, null, null, reply.RunId));
            pending = null;
            attention |= task.Status == WorkspaceTaskStatus.Assigned;
        }
        var bucket = ended ? "Ended" : active.Count > 0 ? "Running" : waiting ? "Waiting"
            : attention ? "Attention" : "Ready";
        return new(bucket, complete, bucket == "Ready" ? pending : null, active, last, waiting, reply?.Reply);
    }
}
