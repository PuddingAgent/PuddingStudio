using Microsoft.EntityFrameworkCore;
using PuddingCode.Pipelines;
using PuddingPlatform.Data;

namespace PuddingPlatform.Services.Pipelines;

internal static class WorkflowDispatchStore
{
    internal static IQueryable<WorkflowDispatch> Dispatch(
        PlatformDbContext db, string operation)
        => db.Database.SqlQuery<WorkflowDispatch>($"""
            SELECT operation,workspace,task,run,node,generation,mode,receiver,session,due,state,policy,
                version,request,command,result,accepted,error,created FROM workflow_dispatches WHERE operation={operation}
            """);

    internal static IQueryable<string> PendingDispatches(
        PlatformDbContext db, long now)
        => db.Database.SqlQuery<string>($"""
            SELECT d.operation Value FROM workflow_dispatches d JOIN pipeline_runs r ON r.run_id=d.run
            WHERE (d.state IN ('queued','sent','accepted','closing') OR
                d.state='review' AND r.status IN ({(int)TaskPipelineRunStatus.Cancelled},{(int)TaskPipelineRunStatus.Failed}))
                AND coalesce(d.lease_until,0)<={now}
            ORDER BY d.due,d.created
            """);

    internal static Task<int> AcquireDispatchAsync(
        PlatformDbContext db, string? owner, long now, string operation, CancellationToken ct)
        => db.Database.ExecuteSqlAsync($"""
            UPDATE workflow_dispatches SET owner={owner},lease_until={now + 60000}
            WHERE operation={operation} AND state IN ('queued','sent','accepted','closing','review')
              AND coalesce(lease_until,0)<={now}
            """, ct);

    internal static Task<int> UpdateVersionAsync(
        PlatformDbContext db, int version, string operation, CancellationToken ct)
        => db.Database.ExecuteSqlAsync($"UPDATE workflow_dispatches SET version={version} WHERE operation={operation}", ct);

    internal static Task<int> MarkSentAsync(
        PlatformDbContext db, string? action, string operation, CancellationToken ct)
        => db.Database.ExecuteSqlAsync($"""
                        UPDATE workflow_dispatches SET state='closing',error={action} WHERE operation={operation}
                        """, ct);

    internal static IQueryable<int> CanPublish(
        PlatformDbContext db, string operation, string? owner)
        => db.Database.SqlQuery<int>($"""
                        SELECT 1 Value FROM workflow_dispatches w JOIN pipeline_runs r ON r.run_id=w.run
                        WHERE w.operation={operation} AND w.owner={owner} AND w.state='queued'
                          AND r.status={(int)TaskPipelineRunStatus.Active}
                          AND w.due>={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}
                        """);

    internal static IQueryable<int> IsQueued(
        PlatformDbContext db, string operation, string? owner)
        => db.Database.SqlQuery<int>($"""
                            SELECT 1 Value FROM workflow_dispatches WHERE operation={operation}
                              AND owner={owner} AND state='queued'
                            """);

    internal static Task<int> ReleaseDispatchAsync(
        PlatformDbContext db, string operation, string? owner)
        => db.Database.ExecuteSqlAsync($"""
                UPDATE workflow_dispatches SET owner=NULL,lease_until=NULL WHERE operation={operation} AND owner={owner}
                """, CancellationToken.None);

    internal static Task<int> BeginRetirementAsync(
        PlatformDbContext db, string code, WorkflowDispatch d, CancellationToken ct)
        => db.Database.ExecuteSqlAsync($"""
            UPDATE workflow_dispatches SET state='closing',error={code}
            WHERE operation={d.Operation} AND state NOT IN ('applied','failed','revoked')
            """, ct);

    internal static Task<int> RetireDispatchAsync(
        PlatformDbContext db, string code, WorkflowDispatch d, CancellationToken ct)
        => db.Database.ExecuteSqlAsync($"""
            UPDATE workflow_dispatches SET state='revoked',request=NULL,error={code} WHERE operation={d.Operation}
              AND state NOT IN ('applied','failed');
            DELETE FROM workflow_subscriptions WHERE operation={d.Operation};
            """, ct);
}
