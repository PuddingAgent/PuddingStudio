using PuddingCode.Pipelines;
using System.Collections.Immutable;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using PuddingPlatform.Data;
using PuddingReviews.Contracts;

namespace PuddingPlatform.Services.Tasks;

/// <summary>Only controlled reports and the frozen diff cross the model boundary.</summary>
internal sealed record TaskGateReview(TaskGateLease Lease, TaskGateSnapshot Snapshot, TaskGateReport[] Reports)
{
    private static Task<bool> HasReviewGrantAsync(PlatformDbContext db, TaskGateLease lease, TaskGatePolicy policy,
        CancellationToken ct) => db.Database.SqlQuery<int>($"""
            SELECT 1 Value FROM workflow_dispatches d JOIN workflow_subscriptions s USING(operation)
            JOIN pipeline_verification_waits w ON w.wait_id=d.operation AND w.run_id=d.run
              AND w.node_id=d.node AND w.attempt=d.generation
            JOIN pipeline_runs r ON r.run_id=w.run_id
            WHERE d.operation={lease.Id} AND d.mode='perRequest' AND d.state='review' AND d.policy={policy.Hash}
              AND d.workspace={lease.Workspace} AND d.task={lease.TaskId} AND d.receiver={policy.ReviewerAgentId}
              AND d.due>{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()} AND s.source='gate' AND s.kind='gate.result'
              AND r.status={(int)TaskPipelineRunStatus.Active}
            """).AnyAsync(ct);

    internal ReviewLogicalKey Key => Lease.Key(Snapshot, GateJson.Serialize(Reports));

    internal bool Matches(ReviewJobView job) =>
        job.Required && job.JobId == Lease.JobId && job.ReviewId == "review-" + Lease.JobId && job.Key == Key &&
        job.ActorId == Snapshot.Policy.ReviewActorId && job.BudgetAccountId == Snapshot.Policy.BudgetAccountId &&
        job.Deadline == Lease.Deadline;

    internal static async Task<bool> AuthorizedAsync(PlatformDbContext db, TaskGatePolicy policy, CancellationToken ct)
        => policy.ReviewerAgentId != policy.AuthorId && policy.ReviewActorId != policy.AuthorId &&
           await db.ExecutionBudgetAccounts.AnyAsync(a => a.AccountId == policy.BudgetAccountId &&
               a.WorkspaceId == policy.WorkspaceId && a.AgentId == policy.ReviewerAgentId, ct);

    private sealed record StoredReport(string Report, byte[] Original, byte[]? Mutant);

    internal static async Task<TaskGateReview> LoadAsync(PlatformDbContext db, TaskGateLease lease,
        TaskGateSnapshot snapshot, CancellationToken ct)
    {
        var rows = await db.Database.SqlQuery<StoredReport>($"""
            SELECT report AS Report, original AS Original, mutant AS Mutant FROM gate_machine_reports
            WHERE run_id={lease.Id} ORDER BY check_id
            """).ToListAsync(ct);
        var reports = rows.Select(row =>
        {
            var report = GateJson.Read<TaskGateReport>(row.Report);
            if (report.Baseline.TrxHash != Convert.ToHexString(SHA256.HashData(row.Original)) ||
                report.Mutation?.TrxHash != (row.Mutant == null ? null : Convert.ToHexString(SHA256.HashData(row.Mutant))))
                throw new GateIssue("report_hash_mismatch");
            return report;
        }).ToArray();
        var policy = snapshot.Policy;
        policy.Validate();
        var expected = policy.Checks.Where(c => snapshot.Files.Any(c.Matches)).ToArray();
        if (expected.Length == 0 || expected.Length != reports.Length ||
            !snapshot.Selected.SequenceEqual(expected.Select(c => c.Id)) ||
            !expected.Select(c => c.Id).ToHashSet().SetEquals(reports.Select(r => r.CheckId)))
            throw new GateIssue("missing_report");
        foreach (var check in expected)
        {
            var report = reports.Single(r => r.CheckId == check.Id);
            if (report.Failure != null || report.DefinitionHash != GateJson.Hash(GateJson.Serialize(check)) ||
                report.Baseline is not { ExitCode: 0, Failed: 0 } || report.Baseline.Executed != check.Tests.Length ||
                report.Baseline.Passed != check.Tests.Length || !check.Tests.SequenceEqual(report.Baseline.Targets) ||
                (check.Mutation is { } m ? report.Mutation is not { ExitCode: 1, Executed: 1, Failed: 1, Passed: 0 } ||
                    !report.Mutation.Targets.SequenceEqual([m.Test]) : report.Mutation != null))
                throw new GateIssue("unverified_report");
        }
        return new(lease, snapshot, reports);
    }

    internal ReviewInputSnapshot Input()
    {
        var policy = Snapshot.Policy;
        var criteria = Snapshot.Requirements.Select((t, i) => new ReviewCriterion($"criterion-{i + 1}", t)).ToImmutableArray();
        var evidence = ImmutableArray.CreateBuilder<ReviewEvidenceItem>();
        void Add(string id, string text)
        {
            if (text.Length > 7400) throw new GateIssue("review_input_too_large");
            evidence.Add(new(id, EvidenceKind.CheckReport, "task-gate", $"gate://{Lease.Id}/{id}",
                GateJson.Hash(text), Reports.Max(r => r.Finished), "controlled-check", false, "0", text));
        }

        Add("checks", GateJson.Serialize(new { policy.BaseCommit, Snapshot.Commit, Reports }));
        var diff = Snapshot.Diff;
        for (int index = 0, part = 1; index < diff.Length; part++)
        {
            var count = Math.Min(7200, diff.Length - index);
            if (char.IsHighSurrogate(diff[index + count - 1])) count--;
            Add($"diff-{part}", diff.Substring(index, count));
            index += count;
        }
        if (criteria.Length is < 1 or > 16 || criteria.Any(c => c.Text.Length > 2000) ||
            Snapshot.Title.Length > 3600 || evidence.Count is < 2 or > 32)
            throw new GateIssue("review_input_too_large");
        return new("review-" + Lease.JobId, Key,
            Snapshot.Title + "\n逐项独立核验完整差异及测试，结论须引用 checks 和对应 diff 证据。", criteria,
            evidence.ToImmutable(), true, [], "task-gate-v1", policy.Hash, policy.BudgetAccountId, Lease.Deadline, policy.ReviewActorId);
    }

    internal bool Passed(ReviewJobView job)
    {
        if (!Matches(job) || job.State != ReviewJobState.Completed ||
            job.Outcome is not { Finding: ReviewFindingValue.Satisfied, Level: ReviewEvidenceLevel.CheckVerified } outcome)
            return false;
        var input = Input();
        return outcome.Criteria.Length == input.Criteria.Length && input.Criteria.All(c =>
            outcome.Criteria.Count(x => x.CriterionId == c.CriterionId && x.Outcome == CriterionOutcomeValue.Supported &&
                x.EvidenceIds.Contains("checks") && x.EvidenceIds.Any(id => id.StartsWith("diff-", StringComparison.Ordinal)) &&
                x.EvidenceIds.All(id => input.FindEvidence(id) != null)) == 1);
    }

    internal static async ValueTask<ReviewEvidenceReadResult> ReadAsync(IDbContextFactory<PlatformDbContext> factory,
        ReviewJobView job, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var lease = await TaskGateQueue.CurrentAsync(db, job.Key.ObjectiveVersion, ct);
        if (lease != null && lease.JobId == job.JobId && lease.Deadline > DateTimeOffset.UtcNow &&
            await TaskGateQueue.SnapshotAsync(db, lease.Id, ct) is { } snapshot &&
            await AuthorizedAsync(db, snapshot.Policy, ct) &&
            (lease.Source != "workflow" || snapshot.Policy.Workflow?.Relay == null ||
                await HasReviewGrantAsync(db, lease, snapshot.Policy, ct)))
        {
            var review = await LoadAsync(db, lease, snapshot, ct);
            if (review.Matches(job)) return new(review.Input(), null);
        }
        // A stale job must not stay claimable forever as "Waiting".
        throw new ReviewException(ReviewErrorCodes.VersionMismatch, "Task gate snapshot expired.");
    }
}
