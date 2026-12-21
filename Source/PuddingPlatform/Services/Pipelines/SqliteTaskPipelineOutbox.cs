using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PuddingCode.Abstractions;
using PuddingCode.Pipelines;
using PuddingCode.Platform;
using PuddingExecutionResources.Contracts;
using PuddingPipelinePolicy.Contracts;
using PuddingPlatform.Data;
using PuddingPlatform.Services.Tasks;
using static PuddingPlatform.Services.Pipelines.MessageFabricNodeAdapter;

namespace PuddingPlatform.Services.Pipelines;

public sealed partial class SqliteTaskPipelineService
{
    private static Task<WorkflowDispatch?> FindDispatchAsync(PlatformDbContext db, string operation, CancellationToken ct)
        => db.Database.SqlQuery<WorkflowDispatch>($"""
            SELECT operation,workspace,task,run,node,generation,mode,receiver,session,due,state,policy,
                version,request,command,result,accepted,error,created FROM workflow_dispatches WHERE operation={operation}
            """).SingleOrDefaultAsync(ct);

    internal async Task ReconcileRelayAsync(CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var pending = await db.Database.SqlQuery<string>($"""
            SELECT d.operation Value FROM workflow_dispatches d JOIN pipeline_runs r ON r.run_id=d.run
            WHERE (d.state IN ('queued','sent','accepted','closing') OR
                d.state='review' AND r.status IN ({(int)TaskPipelineRunStatus.Cancelled},{(int)TaskPipelineRunStatus.Failed}))
                AND coalesce(d.lease_until,0)<={now}
            ORDER BY d.due,d.created
            """).ToListAsync(ct);
        foreach (var operation in pending)
        {
            try { await ReconcileOneAsync(operation, ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Workflow reconciliation deferred for {Operation}", operation);
            }
        }
        await ProjectAsync(db, ct);
    }

    private async Task ReconcileOneAsync(string operation, CancellationToken ct)
    {
        var owner = Guid.NewGuid().ToString("N");
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (await db.Database.ExecuteSqlAsync($"""
            UPDATE workflow_dispatches SET owner={owner},lease_until={now + 60000}
            WHERE operation={operation} AND state IN ('queued','sent','accepted','closing','review')
              AND coalesce(lease_until,0)<={now}
            """, ct) != 1) return;

        var d = (await FindDispatchAsync(db, operation, ct))!;
        try
        {
            var run = await GetRunAsync(d.Run, ct);
            if (run?.Status == TaskPipelineRunStatus.Paused) return;
            if (run?.Status != TaskPipelineRunStatus.Active || run.WorkspaceId != d.Workspace || run.TaskId != d.Task ||
                !run.Nodes.Any(n => n.NodeId == d.Node && n.Attempt == d.Generation &&
                    n.Status == PipelineNodeLifecycleStatus.Running))
            {
                await RetireAsync(d, "workflow_stale", ct);
                return;
            }
            if (d.State == "closing") throw new GateIssue(d.Error!);
            var options = _gates?.CurrentValue ?? throw new GateIssue("policy_missing");
            var policy = Policy(options, d.Workspace, d.Task);
            if (policy?.Workflow?.Relay == null || policy.Hash != d.Policy) throw new GateIssue("workflow_policy_changed");
            RequireGrant(options, policy, d.Mode);
            string? action;
            await using (var tx = await db.Database.BeginTransactionAsync(ct))
            {
                var version = await db.WorkspaceTasks.Where(t => t.WorkspaceId == d.Workspace && t.TaskId == d.Task)
                    .Select(t => t.Version).SingleAsync(ct);
                if (version != d.Version)
                {
                    await ReceiveAsync(db, d, "task", "task.updated", $"{d.Task}-{version}", d.Task, now, ct);
                    await db.Database.ExecuteSqlAsync($"UPDATE workflow_dispatches SET version={version} WHERE operation={operation}", ct);
                }
                try { await RequireBoundAsync(db, run, policy, ct); }
                catch (GateIssue)
                {
                    await tx.CommitAsync(ct);
                    throw;
                }
                action = d.State == "accepted" ? "accepted" : await ProbeAsync(db, d,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ct);
                if (action is "message.dead_letter" or "timer.timeout")
                    await db.Database.ExecuteSqlAsync($"""
                        UPDATE workflow_dispatches SET state='closing',error={action} WHERE operation={operation}
                        """, ct);
                await tx.CommitAsync(ct);
            }
            switch (action)
            {
                case null: return;
                case "publish":
                    if (_relay == null) throw new GateIssue("workflow_adapter_missing");
                    await ReserveRelayAsync(db, d, policy, ct);
                    if (await db.Database.SqlQuery<int>($"""
                        SELECT 1 Value FROM workflow_dispatches w JOIN pipeline_runs r ON r.run_id=w.run
                        WHERE w.operation={operation} AND w.owner={owner} AND w.state='queued'
                          AND r.status={(int)TaskPipelineRunStatus.Active}
                          AND w.due>={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}
                        """).SingleOrDefaultAsync(ct) != 1) return;
                    var command = await _relay.PublishAsync(db, d, policy, ct);
                    await using (var tx = await db.Database.BeginTransactionAsync(ct))
                    {
                        if (!await db.Database.SqlQuery<int>($"""
                            SELECT 1 Value FROM workflow_dispatches WHERE operation={operation}
                              AND owner={owner} AND state='queued'
                            """).AnyAsync(ct)) return;
                        await AcknowledgeAsync(db, d, command, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ct);
                        await tx.CommitAsync(ct);
                    }
                    return;
                case "accepted":
                    await ApplyRelayAsync(db, (await FindDispatchAsync(db, operation, ct))!, run, policy, ct);
                    return;
                default: throw new GateIssue(action);
            }
        }
        catch (Exception ex) when (ex is GateIssue or ExecutionResourceException or JsonException or AgentConfigurationException or PipelineTaskBlockedException)
        {
            var code = ex switch
            {
                GateIssue issue => issue.Message,
                PipelineTaskBlockedException => "workflow_dependency_changed",
                ExecutionResourceException budget => budget.Code,
                JsonException => "workflow_invalid_result",
                _ => "workflow_executor_invalid"
            };
            await RetireAsync(d, code, ct);
        }
        finally
        {
            await db.Database.ExecuteSqlAsync($"""
                UPDATE workflow_dispatches SET owner=NULL,lease_until=NULL WHERE operation={operation} AND owner={owner}
                """, CancellationToken.None);
        }
    }

    private async Task RetireAsync(WorkflowDispatch d, string code, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        // Close admission before requesting cancellation. TaskConclusionGate still sees
        // outstanding commands until the execution journal confirms that they stopped.
        if (await db.Database.ExecuteSqlAsync($"""
            UPDATE workflow_dispatches SET state='closing',error={code}
            WHERE operation={d.Operation} AND state NOT IN ('applied','failed','revoked')
            """, ct) != 1) return;
        if (_controls != null && d.Mode != Reviewer)
        {
            var turn = await db.ChatExecutionCommands.Where(c => c.WorkspaceId == d.Workspace &&
                c.SessionId == d.Session && c.ClientRequestId == d.Operation && c.TerminalSequence == null)
                .Select(c => c.TurnId).SingleOrDefaultAsync(ct);
            if (turn != null)
                await _controls.SubmitAsync(new(d.Session, turn, ControlMessageKind.CancelRequested,
                    "workflow_revoked", "workflow", 1000), ct);
        }
        var reservation = await db.ExecutionBudgetReservations.AsNoTracking().SingleOrDefaultAsync(r => r.OperationId == d.Operation, ct);
        if (reservation?.State == 1)
            await _budgets.MarkUnknownAsync(new(reservation.ReservationId, d.Operation, d.Generation, code), ct);
        else if (reservation?.State == 0)
            await _budgets.ReleaseAsync(new(reservation.ReservationId, d.Operation), ct);
        await FailRelayAsync(d.Run, d.Node, d.Generation, code, d.Operation, ct);
        if (d.Mode == Persistent)
            await db.MessageDeliveries.Where(x => x.WorkspaceId == d.Workspace && x.MessageId == d.Operation &&
                x.TargetKind == WorkflowEndpoint && x.TargetId == d.Receiver && x.Status == "delivering")
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "dead_letter").SetProperty(x => x.LeaseUntil, (long?)null)
                    .SetProperty(x => x.LastError, code), ct);
        await db.Database.ExecuteSqlAsync($"""
            UPDATE workflow_dispatches SET state='revoked',request=NULL,error={code} WHERE operation={d.Operation}
              AND state NOT IN ('applied','failed');
            DELETE FROM workflow_subscriptions WHERE operation={d.Operation};
            """, ct);
    }
}
