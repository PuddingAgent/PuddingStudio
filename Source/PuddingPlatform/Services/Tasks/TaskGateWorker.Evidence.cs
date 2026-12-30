using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Eventing;

namespace PuddingPlatform.Services.Tasks;

internal sealed partial class TaskGateWorker
{
    // A dynamic review never runs a command or chooses a directory from a submitted post.
    // A previously frozen automatic run still requires its pinned policy, even after a restart.
    private async Task ProcessEvidenceAsync(TaskGateQueue.Candidate key, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var policy = new TaskGatePolicy { WorkspaceId = key.Workspace, TaskId = key.TaskId };
        var limits = options.CurrentValue;
        var lease = await TaskGateQueue.ClaimAsync(db, policy, limits.ParallelismPerWorkspace, ct,
            limits.PipelineWorkers, evidenceOnly: true);
        if (lease == null) return;
        try
        {
            await TaskGateQueue.WriteAsync(factory, lease, async d =>
            {
                if (!options.CurrentValue.TryResolveCard(key.Workspace, key.TaskId, out var configured) || configured != null)
                {
                    await TaskGateQueue.ReleaseAsync(d, lease, "queued", 0, ct);
                    return;
                }
                using var input = JsonDocument.Parse(lease.Submission);
                policy.AuthorId = lease.Source == "post"
                    ? input.RootElement.GetProperty("post").GetProperty("authorId").GetString()! : lease.Initiator;
                if (lease.Source == "post" && grants != null && policy.AuthorId == lease.Initiator)
                    policy.PostAgentActorId = (await grants.ReadCallerAsync(key.Workspace, policy.AuthorId, ct))?.CliBinding?.ActorId;
                var target = await TaskGateSettlement.InspectAsync(d, lease, policy, grants, ct, evidenceOnly: true);
                if (lease.Deadline <= DateTimeOffset.UtcNow) throw new GateIssue("gate_timeout");
                if (!target.Stopped)
                {
                    await TaskGateQueue.ReleaseAsync(d, lease, "queued", 10, ct);
                    return;
                }
                await TaskGateSettlement.HandOffAsync(d, lease, target, policy.AuthorId, ct);
            }, ct);
        }
        catch (GateIssue issue)
        {
            await TaskGateQueue.WriteAsync(factory, lease, d =>
                TaskGateSettlement.ReturnAsync(d, lease, null, issue.Message, null, ct), ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            await RetryAsync(lease, "review_unavailable", ct);
        }
    }
}

internal static partial class TaskGateSettlement
{
    internal static async Task HandOffAsync(PlatformDbContext db, TaskGateLease lease, TaskGateTarget target,
        string author, CancellationToken ct)
    {
        var task = target.TaskRow;
        var state = await TaskEvidence.ReadAsync(db, task, ct);
        var missing = state.Missing(4);
        if (missing.Length == 0 && (author != task.ImplementerActorId ||
            TaskEvidence.Same(author, task.ReviewerActorId))) missing = ["implement_and_self_test (implementerId)"];
        bool complete = missing.Length == 0;
        var now = DateTimeOffset.UtcNow;
        var status = complete ? "awaiting_signoff" : "attention";
        var reason = complete ? "checklist.request_review" : "task.checklist_incomplete";
        task.CurrentGateRunId = null;
        task.AutoDispatchEnabled = false;
        Release(target, now, complete);
        // Retiring the assignment advances delivery_revision. Carry only the just-validated
        // implementation into the new revision. Never reuse a prior review or merge.
        task.Status = complete ? WorkspaceTaskStatus.NeedsReview : WorkspaceTaskStatus.Blocked;
        task.BlockerKind = complete ? null : reason;
        task.BlockerReason = complete ? null : "请补齐交付证据 " + string.Join("、", missing);
        await EventAsync(db, task, lease, complete ? TaskEventType.TaskUpdated : TaskEventType.TaskBlocked,
            reason, lease.Id, now, ct);
        await db.Entry(task).ReloadAsync(ct);
        if (complete)
        {
            await state.SetAsync(db, task, TaskEvidence.Implement, author, state[TaskEvidence.Implement].Evidence!, ct);
            await TaskCommandService.BeginReviewAsync(db, task, state, ct, lease.Id);
        }
        await db.Database.ExecuteSqlAsync($"""
            UPDATE gate_runs SET status={status},failure_code={(complete ? null : reason)},
                evidence_summary={GateJson.Serialize(new { missing })},lease_owner=NULL,lease_until_utc=NULL
            WHERE gate_run_id={lease.Id}
            """, ct);
        await DomainEventOutboxWriter.GateAsync(db, task, lease.Id, complete ? "review" : "needs_human_choice",
            lease.Attempt, "task-gate", "system", now, ct, complete ? null : reason);
    }
}
