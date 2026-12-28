using Microsoft.EntityFrameworkCore;
using PuddingCode.Pipelines;
using PuddingPipelinePolicy.Contracts;
using PuddingPlatform.Data;

namespace PuddingPlatform.Services.Tasks;

internal sealed partial class TaskInboxReader
{
    private sealed record PendingStage(string TaskId, string? Owner, string StageId, string StageKey,
        int StageVersion, int Round, string? AgentId, string? DeliveryId);

    // Match TaskStage.AwaitsHuman in room order, including a rollback from archive to ready approval.
    // Keep the delivery body and evidence in the room.
    private static Task<List<PendingStage>> ReadPendingStagesAsync(PlatformDbContext db, string ws, string ids, CancellationToken ct)
        => db.Database.SqlQuery<PendingStage>($"""
            SELECT s.task TaskId, s.actor Owner, s.id StageId, s.kind StageKey, s.agent AgentId,
              json_extract(s.body,'$.version') StageVersion, json_extract(s.body,'$.round') Round,
              json_extract(s.body,'$.deliveryId') DeliveryId
            FROM task_stages s JOIN workspace_tasks t ON t.workspace_id=s.ws AND t.task_id=s.task
            WHERE s.ws={ws} AND s.task IN (SELECT value FROM json_each({ids}))
              AND (s.state='waiting_human' OR (s.kind='approve' AND s.state='ready'))
              AND json_extract(s.body,'$.templateId')=t.dispatch_policy_template_id
            ORDER BY s.ordinal
            """).ToListAsync(ct);

    private sealed record InboxNode(string TaskId, string RunId, string Creator, TaskPipelineRunStatus Phase,
        string NodeId, int Attempt, string Title, string? AgentId, PipelineNodeLifecycleStatus State,
        string? Question, long Updated, long? Next, bool Latest, bool Live);

    // Run status is a roll-up. A waiting node can coexist with a running sibling.
    private static Task<List<InboxNode>> ReadNodesAsync(PlatformDbContext db, string ws, string ids, long now, CancellationToken ct)
        => db.Database.SqlQuery<InboxNode>($"""
            SELECT r.task_id TaskId, r.run_id RunId, r.created_by Creator, r.status Phase,
              n.node_id NodeId, n.title Title, n.status State, n.attempt Attempt,
              n.last_question_for_human Question, n.updated_at Updated, n.next_eligible_at 'Next',
              nullif(c.agent_instance_id,'workflow-agent') AgentId,
              coalesce(c.status IN ('pending','leased') OR (c.status='running' AND
                (x.run_id IS NULL OR (x.completed_at IS NULL AND x.status='running' AND x.lease_until>{now}))),0) Live,
              NOT EXISTS(SELECT 1 FROM pipeline_runs later WHERE later.workspace_id=r.workspace_id
                AND later.task_id=r.task_id AND later.created_at>r.created_at) Latest
            FROM pipeline_runs r JOIN pipeline_node_runs n USING(run_id)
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
            WHERE r.workspace_id={ws} AND r.task_id IN (SELECT value FROM json_each({ids}))
              AND r.status NOT IN ({(int)TaskPipelineRunStatus.Completed},{(int)TaskPipelineRunStatus.Cancelled})
            """).ToListAsync(ct);

    private sealed record InboxAssignment(string TaskId, string AssignmentId, int Number, string AgentId,
        DateTimeOffset Updated, DateTimeOffset? Released, bool Retrying, bool Live);

    private static Task<List<InboxAssignment>> ReadAttemptsAsync(PlatformDbContext db, string ws, string ids, long now, CancellationToken ct)
        => db.Database.SqlQuery<InboxAssignment>($"""
            SELECT a.task_id TaskId, a.attempt_id AssignmentId, a.attempt_number Number, a.agent_id AgentId,
              a.updated_at_utc Updated, a.released_at_utc Released,
              coalesce(d.status='retrying' OR c.status IN ('pending','leased'),0) Retrying,
              coalesce((d.status='delivering' AND d.lease_until>{now})
                OR (x.completed_at IS NULL AND x.status='running' AND x.lease_until>{now}),0) Live
            FROM task_assignment_attempts a
            LEFT JOIN task_execution_bindings b ON b.task_id=a.task_id AND b.assignment_id=a.attempt_id
            LEFT JOIN message_deliveries d ON d.delivery_id=b.delivery_id AND d.workspace_id=a.workspace_id
              AND d.target_kind='agent' AND d.target_id=a.agent_id AND d.handling_mode='execute'
            LEFT JOIN chat_execution_commands c ON c.workspace_id=a.workspace_id AND c.agent_instance_id=a.agent_id
              AND (b.session_id IS NULL OR b.session_id=c.session_id)
              AND c.command_id=coalesce((SELECT command_id FROM execution_runs WHERE run_id=b.execution_id),b.execution_id)
            LEFT JOIN execution_runs x ON x.command_id=c.command_id AND x.attempt=c.attempt_count AND x.conversation_id=c.session_id
            WHERE a.workspace_id={ws} AND a.task_id IN (SELECT value FROM json_each({ids}))
            """).ToListAsync(ct);

    private sealed record InboxToolApproval(string TaskId, string SessionId, string ApprovalId, string Description,
        string AgentId, string Occurred, string Expires);

    // Only explicitly bound, live commands. A shared conversation alone never establishes task ownership.
    private static async Task<List<(string TaskId, TaskInboxRequest Request)>> ReadApprovalsAsync(
        PlatformDbContext db, string ws, string actor, DateTimeOffset now, CancellationToken ct)
    {
        var rows = await db.Database.SqlQuery<InboxToolApproval>($"""
            WITH commands AS (
              SELECT t.task_id, c.command_id, c.session_id, c.agent_instance_id FROM workspace_tasks t
              JOIN task_execution_bindings b ON b.task_id=t.task_id AND b.assignment_id=t.active_assignment_id
              JOIN chat_execution_commands c ON c.workspace_id=t.workspace_id AND c.session_id=b.session_id
                AND c.command_id=coalesce((SELECT command_id FROM execution_runs WHERE run_id=b.execution_id),b.execution_id)
              WHERE t.workspace_id={ws} AND c.status='running'
              UNION
              SELECT b.task_id,c.command_id,c.session_id,c.agent_instance_id FROM task_goal_bindings b
              JOIN goal_iterations i ON i.goal_run_id=b.goal_run_id
              JOIN chat_execution_commands c ON c.command_id=i.command_id AND c.workspace_id=b.workspace_id
              WHERE b.workspace_id={ws} AND b.status='active' AND c.status='running'
              UNION
              SELECT r.task_id,c.command_id,c.session_id,c.agent_instance_id FROM pipeline_runs r
              JOIN pipeline_node_runs n USING(run_id)
              JOIN chat_execution_commands c ON c.workspace_id=r.workspace_id AND c.session_id=n.sub_session_id
                AND c.workflow_node_json IS NOT NULL AND c.status='running'
                AND json_extract(c.workflow_node_json,'$.Request.RunId')=r.run_id
                AND json_extract(c.workflow_node_json,'$.Request.Node.NodeId')=n.node_id
                AND json_extract(c.workflow_node_json,'$.Request.Attempt')=n.attempt
              WHERE r.workspace_id={ws} AND r.task_id IS NOT NULL AND n.status={(int)PipelineNodeLifecycleStatus.Running}
                AND r.status NOT IN ({(int)TaskPipelineRunStatus.Completed},{(int)TaskPipelineRunStatus.Failed},{(int)TaskPipelineRunStatus.Cancelled})
            )
            SELECT c.task_id TaskId, c.session_id SessionId, c.agent_instance_id AgentId, e.occurred_at Occurred,
              json_extract(e.payload,'$.approvalId') ApprovalId, json_extract(e.payload,'$.description') Description,
              json_extract(e.payload,'$.expiresAt') Expires
            FROM commands c JOIN conversation_events e ON e.command_id=c.command_id AND e.conversation_id=c.session_id
            WHERE e.workspace_id={ws} AND e.type='approval.requested' AND json_extract(e.payload,'$.source')='studio-cli'
              AND json_extract(e.payload,'$.actorId')={actor}
              AND NOT EXISTS(SELECT 1 FROM conversation_events x WHERE x.conversation_id=e.conversation_id
                AND x.type='approval.resolved' AND json_extract(x.payload,'$.approvalId')=json_extract(e.payload,'$.approvalId'))
            """).ToListAsync(ct);
        List<(string, TaskInboxRequest)> result = [];
        foreach (var a in rows.DistinctBy(a => (a.TaskId, a.SessionId, a.ApprovalId)))
        {
            if (!DateTimeOffset.TryParse(a.Expires, out var expires) || expires <= now) continue;
            result.Add((a.TaskId, new("tool", a.Description, DateTimeOffset.Parse(a.Occurred), a.AgentId,
                RequestId: a.ApprovalId, SessionId: a.SessionId, ExpiresAtUtc: expires)));
        }
        return result;
    }
}
