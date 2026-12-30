using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Pipelines;
using PuddingPipelinePolicy.Contracts;
using PuddingPlatform.Data;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatform.Services.Pipelines;

internal sealed class PipelineSettlement(TaskPipelineContext pipeline)
{
    // Only retire platform leases after the merge and gate receipt are durable. A busy or dirty
    // checkout is kept for the next reconciliation. No branch or history is deleted.
    internal async Task ReleaseMergedAsync(PlatformDbContext db, string gate, CancellationToken ct)
    {
        var runId = await WorkflowSettlementStore.MergeRun(db, gate).SingleOrDefaultAsync(ct);
        if (runId == null || await pipeline.Runs.GetRunAsync(runId, ct) is not { Status: TaskPipelineRunStatus.Completed } run) return;
        foreach (var node in run.Nodes.Where(n => n.LeaseId != null && Directory.Exists(n.WorkingDirectoryPath)))
        {
            await pipeline.Isolation.ReleaseAsync(new()
            {
                LeaseId = node.LeaseId!, SharedFromLeaseId = node.SharedFromLeaseId, RunId = runId, NodeId = node.NodeId, Attempt = node.Attempt,
                WorkingDirectoryPath = node.WorkingDirectoryPath!, GitBranchName = node.GitBranchName,
                GitRepositoryRoot = node.GitRepositoryRoot, RequireCleanWorktree = true,
                EffectiveMode = PuddingWorkspaceIsolation.Contracts.WorkspaceIsolationMode.IsolatePerNode
            }, false, ct);
        }
        await WorkflowSettlementStore.MarkCleanedAsync(db, gate, ct);
    }

    internal static async Task<WorkflowWait> GetWaitAsync(PlatformDbContext db, TaskGateLease lease, TaskGatePolicy policy,
        CancellationToken ct)
    {
        var wait = await WorkflowSettlementStore.ActiveWait(
            db, lease.Id, lease.Workspace, lease.TaskId, lease.Revision, policy.Hash, lease.Deadline).SingleOrDefaultAsync(ct);
        if (wait == null || policy.Workflow == null || lease.Assignment != null || lease.Initiator != policy.AuthorId)
            throw new GateIssue("workflow_wait_mismatch");
        return wait;
    }

    // Runs in the HG-3 lease transaction. A duplicate callback cannot commit a second envelope.
    internal static async Task FinishWaitAsync(PlatformDbContext db, TaskGateLease lease, TaskGateSnapshot? snapshot,
        string? ticket, bool retry, CancellationToken ct)
    {
        var wait = await WorkflowSettlementStore.WaitByGate(db, lease.Id).SingleAsync(ct);
        var ok = ticket == null;
        var next = ok ? PipelineNodeLifecycleStatus.Completed :
            retry ? PipelineNodeLifecycleStatus.Ready : PipelineNodeLifecycleStatus.Failed;
        var state = ok ? TaskPipelineRunStatus.Completed : retry ? TaskPipelineRunStatus.Active : TaskPipelineRunStatus.Failed;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await PipelineReceipts.RecordGateAsync(db, lease, wait, ok ? "passed" : retry ? "returned" : "failed", now, ct);
        var run = wait.RunId;
        var node = wait.NodeId;
        var changed = await WorkflowSettlementStore.SettleNodeAsync(db, next, retry, now, ok, run, node, wait, ticket ?? lease.Id, ct);
        if (changed != 1) throw new GateIssue("workflow_wait_stale");
        await WorkflowSettlementStore.SettleRunAsync(db, state, now, retry, run, ok, node, wait, ct);
        var conn = db.Database.GetDbConnection();
        var tx = db.Database.CurrentTransaction!.GetDbTransaction();
        if (ok)
        {
            if (snapshot == null || snapshot.Commit != wait.Head) throw new GateIssue("workflow_head_changed");
            var summary = "gate://" + lease.Id;
            if (snapshot.Policy.Workflow?.Relay?.ExecutorPool != null)
            {
                var review = await TaskGateReview.LoadAsync(db, lease, snapshot, ct);
                var signatures = await WorkflowSettlementStore.Signatures(db, run, node, wait, "sign-" + lease.Id, snapshot.Policy.Hash).ToListAsync(ct);
                if (snapshot.Policy.Workflow.Relay.VerifierPool != null && signatures.Count != 1)
                    throw new GateIssue("workflow_signature_missing");
                string? mergedCommit = null;
                if (snapshot.Policy.Workflow.Relay.MergeBranch is { } target)
                {
                    mergedCommit = await WorkflowSettlementStore.MergeCandidate(db, run, target, lease.Id, snapshot.Commit).SingleOrDefaultAsync(ct) ?? throw new GateIssue("merge_receipt_missing");
                }
                summary = GateJson.Serialize(new { gate = summary, snapshot.Commit, mergedCommit, diff = GateJson.Hash(snapshot.Diff),
                    trx = review.Reports, verifier = signatures.SingleOrDefault(), lease.JobId });
            }
            await WorkflowSettlementStore.CommitEnvelopeAsync(
                db, run, node, summary, wait, now, lease.Id, snapshot.Policy.BaseCommit, snapshot.Commit,
                GateJson.Serialize(snapshot.Files), snapshot.Diff, ct);
        }
        else
        {
            await TaskPipelineStore.AppendMessageInternalAsync(conn, tx, run, node, "checker", "task-gate", ticket!, null, null, now, ct);
            if (retry)
            {
                await WorkflowSettlementStore.AttachDeliveryAsync(db, lease.Id, lease.Revision, ct);
                await WorkflowLaunchWrites.BindAsync(db, lease.Workspace, lease.TaskId,
                    [new("main", true, run, WorkflowLaunchWrites.Revision(snapshot!.Policy))], snapshot!.Policy, ct);
            }
        }
        await TaskPipelineStore.AppendEventInternalAsync(conn, tx, run, ok ? TaskPipelineEventTypes.HandoffCommitted : "pipeline.node.returned",
            node, "task-gate", lease.Id, now, ct);
    }
}
