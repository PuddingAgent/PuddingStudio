using Microsoft.EntityFrameworkCore;
using PuddingCode.Pipelines;
using PuddingPipelinePolicy.Contracts;
using PuddingPlatform.Data;

namespace PuddingPlatform.Services.Pipelines;

internal static class WorkflowReceiptStore
{
    internal static Task<int> InsertReceiptAsync(
        PlatformDbContext db, string id, string cause, long at, string disposition, WorkflowDispatch d,
        string source, string kind, CancellationToken ct)
        => db.Database.ExecuteSqlAsync($"""
            INSERT OR IGNORE INTO workflow_receipts(operation,source,event,kind,causation,accepted,disposition)
            SELECT s.operation,s.source,{id},s.kind,{cause},{at},{disposition} FROM workflow_subscriptions s
            JOIN workflow_dispatches w USING(operation)
            WHERE s.operation={d.Operation} AND s.source={source} AND s.kind={kind}
              AND w.workspace={d.Workspace} AND w.task={d.Task} AND w.run={d.Run} AND w.node={d.Node}
              AND w.generation={d.Generation} AND w.receiver={d.Receiver} AND w.session={d.Session}
            """, ct);

    internal static Task<int> AcknowledgeDispatchAsync(
        PlatformDbContext db, string command, WorkflowDispatch d, CancellationToken ct)
        => db.Database.ExecuteSqlAsync($"""
            UPDATE workflow_dispatches SET state='sent',command={command} WHERE operation={d.Operation}
            """, ct);

    internal static Task<int> RecordTurnAsync(
        PlatformDbContext db, long accepted, WorkflowDispatch d, string signature, string turnJson,
        CancellationToken ct)
        => db.Database.ExecuteSqlAsync($"""
                        UPDATE workflow_dispatches SET state=CASE WHEN mode={signature} THEN 'signing' ELSE 'accepted' END,executing=0,accepted={accepted},result={turnJson}
                        WHERE operation={d.Operation} AND state IN ('sent','signing') AND due>={accepted}
                        """, ct);

    internal static IQueryable<int> IsRelayRun(
        PlatformDbContext db, WorkflowWait wait, string relayRevision)
        => db.Database.SqlQuery<int>($"""
                SELECT 1 Value FROM pipeline_runs WHERE run_id={wait.RunId} AND revision_id={relayRevision}
                """);

    internal static Task<int> RecordGateAsync(
        PlatformDbContext db, WorkflowWait wait, long now, string outcome, string signature, string leaseId,
        CancellationToken ct)
        => db.Database.ExecuteSqlAsync($"""
            UPDATE workflow_dispatches SET state='failed',request=NULL,executing=0
                WHERE run={wait.RunId} AND node={wait.NodeId} AND generation={wait.Attempt} AND state='signing';
            DELETE FROM workflow_subscriptions WHERE operation IN (SELECT operation FROM workflow_dispatches
                WHERE run={wait.RunId} AND generation={wait.Attempt} AND mode={signature});
            UPDATE workflow_dispatches SET state='applied',accepted={now},result={outcome} WHERE operation={leaseId};
            DELETE FROM workflow_subscriptions WHERE operation={leaseId};
            INSERT INTO workflow_projections(operation,run,outcome) VALUES({leaseId},{wait.RunId},{outcome})
            """, ct);

    internal static IQueryable<string> Unprojected(
        PlatformDbContext db)
        => db.Database.SqlQueryRaw<string>(
            "SELECT operation Value FROM workflow_projections WHERE projected IS NULL LIMIT 64");

    internal static Task<int> MarkProjectedAsync(
        PlatformDbContext db, long now, string? id, CancellationToken ct)
        => db.Database.ExecuteSqlAsync($"""
                UPDATE workflow_projections SET projected={now} WHERE operation={id} AND projected IS NULL
                """, ct);

    internal static IQueryable<string> OriginalWriter(
        PlatformDbContext db, TaskPipelineRunRecord run, string writer)
        => db.Database.SqlQuery<string>($"""
                SELECT receiver Value FROM workflow_dispatches WHERE run={run.RunId} AND mode={writer}
                ORDER BY generation LIMIT 1
                """);

    internal static Task<int> FinishPlanAsync(
        PlatformDbContext db, long now, WorkflowDispatch d, string? output, CancellationToken ct)
        => db.Database.ExecuteSqlAsync($"""
            UPDATE pipeline_node_runs SET status={(int)PipelineNodeLifecycleStatus.Completed},updated_at={now}
                WHERE run_id={d.Run} AND node_id='plan' AND attempt={d.Generation};
            UPDATE pipeline_node_attempts SET fired_port='completed',output_json={output},finished_at={now}
                WHERE run_id={d.Run} AND node_id='plan' AND attempt={d.Generation};
            INSERT INTO pipeline_edge_decisions VALUES({d.Run},'plan-implement','plan',{d.Generation},
                {(int)PuddingPipelineRouting.PipelineEdgeDecision.Taken});
            UPDATE pipeline_node_runs SET status={(int)PipelineNodeLifecycleStatus.Ready},updated_at={now}
                WHERE run_id={d.Run} AND node_id='implement' AND status={(int)PipelineNodeLifecycleStatus.Pending};
            """, ct);

    internal static Task<int> ConsumeDispatchAsync(
        PlatformDbContext db, WorkflowDispatch d, CancellationToken ct)
        => db.Database.ExecuteSqlAsync($"""
            UPDATE workflow_dispatches SET state='applied',request=NULL,owner=NULL,lease_until=NULL
            WHERE operation={d.Operation} AND state='accepted' AND accepted<=due AND EXISTS(
                SELECT 1 FROM pipeline_node_runs n JOIN pipeline_runs r USING(run_id)
                WHERE n.run_id={d.Run} AND n.node_id={d.Node} AND n.attempt={d.Generation}
                  AND n.status={(int)PipelineNodeLifecycleStatus.Running} AND r.status={(int)TaskPipelineRunStatus.Active})
            """, ct);

    internal static Task<int> DeleteSubscriptionAsync(
        PlatformDbContext db, WorkflowDispatch d, CancellationToken ct)
        => db.Database.ExecuteSqlAsync($"DELETE FROM workflow_subscriptions WHERE operation={d.Operation}", ct);

    internal static Task<int> FailAttemptAsync(
        PlatformDbContext db, long now, string error, string run, string node, int attempt, CancellationToken ct)
        => db.Database.ExecuteSqlAsync($"""
            UPDATE pipeline_node_runs SET status={(int)PipelineNodeLifecycleStatus.Failed},updated_at={now},
                last_verification_reason='workflow.attention',last_verification_summary={error}
            WHERE run_id={run} AND node_id={node} AND attempt={attempt}
              AND status IN ({(int)PipelineNodeLifecycleStatus.Running},{(int)PipelineNodeLifecycleStatus.Claimed})
            """, ct);

    internal static Task<int> FailRunAsync(
        PlatformDbContext db, long now, string run, string node, int attempt, string error, string? operation,
        CancellationToken ct)
        => db.Database.ExecuteSqlAsync($"""
            UPDATE pipeline_runs SET status={(int)TaskPipelineRunStatus.Failed},completed_at={now},updated_at={now}
                WHERE run_id={run};
            UPDATE pipeline_node_attempts SET fired_port='failed',finished_at={now}
                WHERE run_id={run} AND node_id={node} AND attempt={attempt};
            UPDATE workflow_dispatches SET state='failed',error={error},request=NULL,owner=NULL,lease_until=NULL
                WHERE operation={operation};
            DELETE FROM workflow_subscriptions WHERE operation={operation};
            """, ct);
}
