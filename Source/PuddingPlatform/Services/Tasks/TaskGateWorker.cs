using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Services.Eventing;
using PuddingReviews.Contracts;

namespace PuddingPlatform.Services.Tasks;

public static class TaskGateRegistration
{
    public static IServiceCollection AddTaskGateWorker(this IServiceCollection services)
    {
        services.AddSingleton<PuddingCode.Tools.IContextualPuddingToolSource, TaskCommentTool>();
        services.AddSingleton<ITaskGateTestProcess, TaskGateContainer>();
        services.AddSingleton<TaskGateMachine>();
        services.AddOptions<TaskStageCheckOptions>().BindConfiguration("TaskStageChecks");
        services.AddSingleton<ITaskStageCheckProcess, TaskStageCheckProcess>();
        services.AddSingleton<TaskStageCheckRunner>();
        services.AddHostedService<TaskStageCheckConsumer>();
        return services.AddHostedService<TaskGateWorker>();
    }
}

/// <summary>Durable queue. Each tick can be the first tick of a fresh process.</summary>
internal sealed partial class TaskGateWorker(IDbContextFactory<PlatformDbContext> factory, IOptionsMonitor<TaskGateOptions> options,
    TaskCompletionSettlementService compensation, TaskGateMachine machine, IReviewJobStore jobs,
    ILogger<TaskGateWorker> logger, Pipelines.SqliteTaskPipelineService? workflows = null,
    IAgentManagementGrantChecker? grants = null, IServiceScopeFactory? scopes = null) : BackgroundService
{
    private HashSet<(TaskGateQueue.Candidate Key, int Count)> _waitingForPolicy = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ScanAsync(stoppingToken);
                if (scopes != null && grants != null)
                    await TaskReviewDelivery.FlushAsync(factory, scopes, grants, logger, stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError("Task gate recovery failed: {Error}", ex.GetType().Name);
            }
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
        }
    }

    internal async Task ScanAsync(CancellationToken ct)
    {
        var cards = options.CurrentValue.Cards;
        var policies = cards.ToLookup(c => new TaskGateQueue.Candidate(c.WorkspaceId, c.TaskId));
        List<TaskGateQueue.Candidate> candidates;
        await using (var db = await factory.CreateDbContextAsync(ct))
            candidates = await TaskGateQueue.CandidatesAsync(db, cards, ct);

        var ready = new List<(TaskGateQueue.Candidate Key, TaskGatePolicy? Policy)>();
        var missing = new HashSet<(TaskGateQueue.Candidate Key, int Count)>();
        foreach (var key in candidates)
        {
            var matches = policies[key];
            var count = matches.Count();
            if (count <= 1) ready.Add((key, matches.SingleOrDefault()));
            else if (missing.Add((key, count)) && !_waitingForPolicy.Contains((key, count)))
                logger.LogWarning("Gate waiting for exactly one TaskGates.Cards policy for {Workspace}/{Task}, found {Count}",
                    key.Workspace, key.TaskId, count);
        }
        _waitingForPolicy = missing;
        await Parallel.ForEachAsync(ready, new ParallelOptions
        {
            MaxDegreeOfParallelism = 8, CancellationToken = ct
        }, async (card, token) =>
        {
            try
            {
                if (card.Policy != null) await ProcessAsync(card.Policy, token);
                else await ProcessEvidenceAsync(card.Key, token);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                logger.LogError("Gate scan failed for {Task}: {Error}", card.Key.TaskId, ex.GetType().Name);
            }
        });
    }

    internal async Task ProcessAsync(TaskGatePolicy card, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var current = await db.WorkspaceTasks.AsNoTracking().Where(t => t.WorkspaceId == card.WorkspaceId &&
            t.TaskId == card.TaskId).Select(t => new { t.CurrentGateRunId, t.ActiveAssignmentId, t.CompletionReceiptId }).SingleOrDefaultAsync(ct);
        if (current == null) return;
        if (current.CompletionReceiptId != null && card.Workflow?.Relay?.MergeBranch != null && workflows != null)
        {
            await workflows.ReleaseMergedAsync(db, current.CurrentGateRunId!, ct);
            return;
        }
        if (current.CurrentGateRunId == null)
        {
            if (current.ActiveAssignmentId == null) return;
            await compensation.RecoverSubmissionAsync(card.WorkspaceId, card.TaskId, ct);
        }
        var lease = await TaskGateQueue.ClaimAsync(db, card, options.CurrentValue.ParallelismPerWorkspace, ct,
            options.CurrentValue.PipelineWorkers);
        if (lease == null) return;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lifetime.CancelAfter(TimeSpan.FromMinutes(15));
        var heartbeat = HeartbeatAsync(lease, lifetime);
        try
        {
            await AdvanceAsync(db, lease, card, lifetime.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (GateIssue issue)
        {
            await FinishIssueAsync(lease, card, issue, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Gate {Run} attempt {Attempt}: {Error}", lease.Id, lease.Attempt, ex.GetType().Name);
            await RetryAsync(lease, ex is OperationCanceledException or TimeoutException ? "check_timeout" : "tool_fault", ct);
        }
        finally
        {
            await lifetime.CancelAsync();
            await heartbeat;
        }
    }

    private async Task HeartbeatAsync(TaskGateLease lease, CancellationTokenSource lifetime)
    {
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(30), lifetime.Token);
                await using var db = await factory.CreateDbContextAsync(lifetime.Token);
                if (!await TaskGateQueue.RenewAsync(db, lease, lifetime.Token)) await lifetime.CancelAsync();
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception) { await lifetime.CancelAsync(); }
    }

    private void RequireCurrentPolicy(TaskGatePolicy policy)
    {
        var matching = options.CurrentValue.Cards.Where(p => p.TaskId == policy.TaskId && p.WorkspaceId == policy.WorkspaceId).ToArray();
        if (matching.Length != 1 || matching[0].Hash != policy.Hash) throw new GateIssue("policy_changed");
    }

    private async Task AdvanceAsync(PlatformDbContext db, TaskGateLease lease, TaskGatePolicy policy, CancellationToken ct)
    {
        policy.Validate();
        RequireCurrentPolicy(policy);
        if (lease.Deadline <= DateTimeOffset.UtcNow) throw new GateIssue("gate_timeout");
        if (lease.Source == "workflow" && policy.Workflow?.Relay != null)
            Pipelines.MessageFabricNodeAdapter.RequireGrant(options.CurrentValue, policy, Pipelines.MessageFabricNodeAdapter.Reviewer);
        var target = await TaskGateSettlement.InspectAsync(db, lease, policy, grants, ct);
        if (!target.Stopped)
        {
            await TaskGateQueue.WriteAsync(factory, lease, d => TaskGateQueue.ReleaseAsync(d, lease, "queued", 10, ct), ct);
            return;
        }
        if (TaskConclusionGate.RequiresDevice(target.TaskRow.AcceptanceCriteria))
            throw new GateIssue("device_evidence_missing", true);
        var git = new TaskGateGit(policy, target.Wait?.Worktree);
        var snapshot = await TaskGateQueue.SnapshotAsync(db, lease.Id, ct);
        if (snapshot == null)
        {
            snapshot = await git.FreezeAsync(target.TaskRow.Title, TaskGateStore.Requirements(target.TaskRow),
                target.ExecutionId, ct);
            if (target.Wait != null && snapshot.Commit != target.Wait.Head) throw new GateIssue("delivery_changed", true);
            snapshot = snapshot with { ReservationFence = target.Reservation?.FencingToken };
            var frozen = GateJson.Serialize(snapshot);
            if (!await TaskGateQueue.WriteAsync(factory, lease, d => d.Database.ExecuteSqlAsync($"""
                INSERT INTO gate_task_snapshots(run_id,frozen,frozen_at) VALUES({lease.Id},{frozen},{DateTimeOffset.UtcNow})
                """, ct), ct)) return;
        }
        if (snapshot.Policy.Hash != policy.Hash || snapshot.Title != target.TaskRow.Title || snapshot.ExecutionId != target.ExecutionId)
            throw new GateIssue("snapshot_changed");

        foreach (var id in snapshot.Selected)
        {
            var saved = await db.Database.SqlQuery<string>($"""
                SELECT report AS Value FROM gate_machine_reports WHERE run_id={lease.Id} AND check_id={id}
                """).SingleOrDefaultAsync(ct);
            TaskGateReport report;
            if (saved != null) report = GateJson.Read<TaskGateReport>(saved);
            else
            {
                var check = policy.Checks.Single(c => c.Id == id);
                using var step = CancellationTokenSource.CreateLinkedTokenSource(ct);
                step.CancelAfter(TimeSpan.FromMinutes(10));
                var evidence = await machine.RunAsync(lease.Id, snapshot, check, step.Token);
                report = evidence.Report;
                if (!await TaskGateQueue.WriteAsync(factory, lease, async d =>
                {
                    await d.Database.ExecuteSqlAsync($"""
                        INSERT INTO gate_machine_reports(run_id,check_id,generation,report,original,mutant)
                        VALUES({lease.Id},{id},{lease.Generation},{GateJson.Serialize(report)},{evidence.Original},{evidence.Mutant})
                        """, ct);
                    await DomainEventOutboxWriter.GateStepCompletedAsync(d, target.TaskRow, lease,
                        report.Failure == null, report.Finished, ct, id);
                }, ct)) return;
            }
            if (report.Failure is { } failure)
                throw new GateIssue(failure, true, report.Baseline.FailedTargets is { } failed
                    ? GateJson.Serialize(new { check = id, failed }) : id);
        }

        var review = await TaskGateReview.LoadAsync(db, lease, snapshot, ct);
        if (!await TaskGateReview.AuthorizedAsync(db, policy, ct)) throw new GateIssue("review_identity_mismatch");
        if (target.Wait != null && policy.Workflow?.Relay?.ExecutorPool != null &&
            !await (workflows ?? throw new GateIssue("workflow_adapter_missing")).ValidateCrewDeliveryAsync(db, target.Wait, review, ct))
        {
            await TaskGateQueue.WriteAsync(factory, lease, d => TaskGateQueue.ReleaseAsync(d, lease, "review", 3, ct), ct);
            return;
        }
        var input = review.Input();
        var job = await jobs.GetAsync(lease.JobId, ct);
        if (job == null)
        {
            var created = await jobs.CreateOrGetAsync(new(lease.JobId, input.ReviewId, input.Key, true,
                input.BudgetAccountId, lease.Deadline, DateTimeOffset.UtcNow, 0, input.ActorId), lease.JobId, ct);
            job = created.Job;
        }
        if (!review.Matches(job)) throw new GateIssue("review_identity_mismatch");
        if (job.State is ReviewJobState.Pending or ReviewJobState.Running)
        {
            await TaskGateQueue.WriteAsync(factory, lease, d => TaskGateQueue.ReleaseAsync(d, lease, "review", 5, ct), ct);
            return;
        }
        if (job.State != ReviewJobState.Completed)
        {
            await RetryAsync(lease, "review_unavailable", ct);
            return;
        }
        var reviewPassed = review.Passed(job);
        if (!await TaskGateQueue.WriteAsync(factory, lease, d => DomainEventOutboxWriter.GateStepCompletedAsync(
            d, target.TaskRow, lease, reviewPassed, job.UpdatedAt, ct), ct)) return;
        if (job.Outcome?.Finding == ReviewFindingValue.NeedsWork)
            throw new GateIssue("review_rejected", true, GateJson.Serialize(job.Outcome.Criteria));
        if (!reviewPassed) throw new GateIssue("review_evidence_gap", true);
        if (await git.HeadAsync(ct) != snapshot.Commit) throw new GateIssue("delivery_changed", true);

        async Task CommitAsync(WorkflowMergeQueue.PreparedMerge? merge)
        {
            await TaskGateQueue.WriteAsync(factory, lease, async d =>
            {
                RequireCurrentPolicy(snapshot.Policy);
                var latest = await TaskGateSettlement.InspectAsync(d, lease, policy, grants, ct);
                if (await git.HeadAsync(ct) != snapshot.Commit) throw new GateIssue("delivery_changed", true);
                await TaskGateSettlement.CompleteAsync(d, lease, latest, snapshot, ct);
                // An optional human approval may still be outstanding. Only publish after every
                // HG-3 assertion succeeded, before the SQLite completion becomes visible.
                if (merge != null && latest.TaskRow.CompletionReceiptId != null)
                    await merge.PublishAsync(d, lease, ct);
            }, ct);
        }
        if (target.Wait != null && policy.Workflow?.Relay?.MergeBranch is { } branch)
        {
            // Preserve the existing approval flow without re-running the merge suite on every idle tick.
            if (policy.ApproverId is { } approver && !await db.Database.SqlQuery<int>($"""
                SELECT 1 Value FROM gate_task_decisions WHERE run_id={lease.Id} AND job_id={lease.JobId}
                    AND actor={approver} AND consumed_at IS NULL
                """).AnyAsync(ct))
            {
                await TaskGateQueue.WriteAsync(factory, lease,
                    d => TaskGateQueue.ReleaseAsync(d, lease, "approval", 10, ct), ct);
                return;
            }
            await WorkflowMergeQueue.RunAsync(factory, machine, lease, target.Wait, snapshot, branch, CommitAsync, ct);
        }
        else await CommitAsync(null);
    }

    private Task RetryAsync(TaskGateLease lease, string fault, CancellationToken ct)
        => TaskGateQueue.WriteAsync(factory, lease, d => lease.Attempt <= 2 && lease.Deadline > DateTimeOffset.UtcNow
            ? TaskGateQueue.ReleaseAsync(d, lease, "queued", lease.Attempt * 30, ct, fault)
            : TaskGateSettlement.ReturnAsync(d, lease, null, fault, null, ct), ct);

    private Task FinishIssueAsync(TaskGateLease lease, TaskGatePolicy policy, GateIssue issue, CancellationToken ct)
        => TaskGateQueue.WriteAsync(factory, lease, async d =>
        {
            var target = issue.Repair ? await TaskGateSettlement.InspectAsync(d, lease, policy, grants, ct) : null;
            await TaskGateSettlement.ReturnAsync(d, lease, target, issue.Message, issue.Detail, ct);
        }, ct);
}
