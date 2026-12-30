using Microsoft.EntityFrameworkCore;
using PuddingCode.Abstractions;
using PuddingCode.Pipelines;
using PuddingCode.Platform;
using PuddingExecutionResources.Contracts;
using PuddingPipelinePolicy.Contracts;
using PuddingPlatform.Data;
using PuddingPlatform.Services.Tasks;
using System.Text.Json;
using static PuddingPlatform.Services.Pipelines.MessageFabricNodeAdapter;

namespace PuddingPlatform.Services.Pipelines;

internal sealed class PipelineOutbox(TaskPipelineContext pipeline)
{
    internal static Task<WorkflowDispatch?> FindDispatchAsync(PlatformDbContext db, string operation, CancellationToken ct)
        => WorkflowDispatchStore.Dispatch(db, operation).SingleOrDefaultAsync(ct);

    internal async Task ReconcileRelayAsync(CancellationToken ct)
    {
        await using var db = await pipeline.DbFactory.CreateDbContextAsync(ct);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var pending = await WorkflowDispatchStore.PendingDispatches(db, now).ToListAsync(ct);
        foreach (var operation in pending)
        {
            try { await ReconcileOneAsync(operation, ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                pipeline.Logger.LogWarning(ex, "Workflow reconciliation deferred for {Operation}", operation);
            }
        }
        await PipelineReceipts.ProjectAsync(db, ct);
    }

    internal async Task ReconcileOneAsync(string operation, CancellationToken ct)
    {
        var owner = Guid.NewGuid().ToString("N");
        await using var db = await pipeline.DbFactory.CreateDbContextAsync(ct);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (await WorkflowDispatchStore.AcquireDispatchAsync(db, owner, now, operation, ct) != 1) return;

        var d = (await FindDispatchAsync(db, operation, ct))!;
        try
        {
            var run = await pipeline.Runs.GetRunAsync(d.Run, ct);
            if (run?.Status == TaskPipelineRunStatus.Paused) return;
            if (run?.Status != TaskPipelineRunStatus.Active || run.WorkspaceId != d.Workspace || run.TaskId != d.Task ||
                !run.Nodes.Any(n => n.NodeId == d.Node && n.Attempt == d.Generation &&
                    n.Status == PipelineNodeLifecycleStatus.Running))
            {
                await RetireAsync(d, "workflow_stale", ct);
                return;
            }
            if (d.State == "closing") throw new GateIssue(d.Error!);
            var options = pipeline.Gates?.CurrentValue ?? throw new GateIssue("policy_missing");
            var policy = PipelineStartup.Policy(options, d.Workspace, d.Task);
            if (policy?.Workflow?.Relay == null || policy.Hash != d.Policy) throw new GateIssue("workflow_policy_changed");
            RequireGrant(options, policy, d.Mode);
            string? action;
            await using (var tx = await db.Database.BeginTransactionAsync(ct))
            {
                var version = await WorkflowContextStore.ReadVersionAsync(db, d, ct);
                if (version != d.Version)
                {
                    await PipelineReceipts.ReceiveAsync(db, d, "task", "task.updated", $"{d.Task}-{version}", d.Task, now, ct);
                    await WorkflowDispatchStore.UpdateVersionAsync(db, version, operation, ct);
                }
                try { await SingleTaskExecution.RequireBoundAsync(db, run, policy, ct); }
                catch (GateIssue)
                {
                    await tx.CommitAsync(ct);
                    throw;
                }
                action = d.State == "accepted" ? "accepted" : await PipelineReceipts.ProbeAsync(db, d,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ct);
                if (action is "message.dead_letter" or "timer.timeout")
                    await WorkflowDispatchStore.MarkSentAsync(db, action, operation, ct);
                await tx.CommitAsync(ct);
            }
            switch (action)
            {
                case null: return;
                case "publish":
                    if (pipeline.RelayAdapter == null) throw new GateIssue("workflow_adapter_missing");
                    await pipeline.Relay.ReserveRelayAsync(db, d, policy, ct);
                    if (await WorkflowDispatchStore.CanPublish(db, operation, owner).SingleOrDefaultAsync(ct) != 1) return;
                    var command = await pipeline.RelayAdapter.PublishAsync(db, d, policy, ct);
                    await using (var tx = await db.Database.BeginTransactionAsync(ct))
                    {
                        if (!await WorkflowDispatchStore.IsQueued(db, operation, owner).AnyAsync(ct)) return;
                        await PipelineReceipts.AcknowledgeAsync(db, d, command, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ct);
                        await tx.CommitAsync(ct);
                    }
                    return;
                case "accepted":
                    await pipeline.Relay.ApplyRelayAsync(db, (await FindDispatchAsync(db, operation, ct))!, run, policy, ct);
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
            await WorkflowDispatchStore.ReleaseDispatchAsync(db, operation, owner);
        }
    }

    internal async Task RetireAsync(WorkflowDispatch d, string code, CancellationToken ct)
    {
        await using var db = await pipeline.DbFactory.CreateDbContextAsync(ct);
        // Close admission before requesting cancellation. TaskConclusionGate still sees
        // outstanding commands until the execution journal confirms that they stopped.
        if (await WorkflowDispatchStore.BeginRetirementAsync(db, code, d, ct) != 1) return;
        if (pipeline.Controls != null && d.Mode != Reviewer)
        {
            var turn = await WorkflowContextStore.ActiveTurnAsync(db, d, ct);
            if (turn != null)
                await pipeline.Controls.SubmitAsync(new(d.Session, turn, ControlMessageKind.CancelRequested,
                    "workflow_revoked", "workflow", 1000), ct);
        }
        var reservation = await WorkflowContextStore.FindReservationAsync(db, d, ct);
        if (reservation?.State == 1)
            await pipeline.Budgets.MarkUnknownAsync(new(reservation.ReservationId, d.Operation, d.Generation, code), ct);
        else if (reservation?.State == 0)
            await pipeline.Budgets.ReleaseAsync(new(reservation.ReservationId, d.Operation), ct);
        await pipeline.Relay.FailRelayAsync(d.Run, d.Node, d.Generation, code, d.Operation, ct);
        if (d.Mode == Persistent)
            await WorkflowContextStore.MarkDeadAsync(db, d, WorkflowEndpoint, code, ct);
        await WorkflowDispatchStore.RetireDispatchAsync(db, code, d, ct);
    }
}
