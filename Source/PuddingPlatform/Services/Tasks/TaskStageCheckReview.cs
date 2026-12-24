using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingReviews.Contracts;

namespace PuddingPlatform.Services.Tasks;

internal sealed record StageFinding(string CriterionId, bool Passed, string Reason, string[] EvidenceIds);

// Invoke the task-bound verifier's budgeted Review model only. No chat transcript, tool grants,
// writable workspace, CLI turn, gate receipt or task transition enters the review contract.
internal sealed class TaskStageCheckReview(IReviewExecutor executor, IAgentManagementGrantChecker crew,
    StageDelivery item, TaskGateSnapshot snapshot, string[] scopes, string delivery, DateTimeOffset deadline)
{
    private readonly TaskGatePolicy _policy = snapshot.Policy;

    internal Task<StageCheck> AssessAsync(PlatformDbContext db, StageCheck[] reports, CancellationToken ct)
    {
        var evidenceRound = reports.Any(c => c.Name.StartsWith("test/", StringComparison.Ordinal));
        var name = evidenceRound ? "review/tests" : "review/diff";
        return StageCheck.MeasureAsync(name, async () =>
        {
            if (string.IsNullOrWhiteSpace(_policy.ReviewActorId) ||
                !await TaskGateReview.AuthorizedAsync(db, _policy, ct)) throw new GateIssue("review_identity_mismatch");
            var agent = await crew.ReadCallerAsync(item.WorkspaceId, _policy.ReviewerAgentId, ct);
            if (agent is not { Lifecycle: "TaskBound", IsEnabled: true, IsFrozen: false, ReclaimedAtUtc: null,
                Crew: { RoleTag: "verifier", Driver: "builtin" } } || agent.Crew.OwnerId != _policy.ReviewActorId ||
                agent.AgentInstanceId != _policy.ReviewerAgentId || agent.WorkspaceId != item.WorkspaceId ||
                agent.BoundTaskId != item.TaskId) throw new GateIssue("reviewer_unavailable");

            var input = Input(reports, evidenceRound);
            var result = await executor.ReviewAsync(input, input.ReviewId, ct).AsTask().WaitAsync(ct);
            if (result.ObjectiveVersion != input.Key.ObjectiveVersion ||
                result.AcceptanceContractVersion != input.Key.AcceptanceContractVersion ||
                result.ArtifactSetHash != input.Key.ArtifactSetHash || result.PromptVersion != input.PromptVersion ||
                result.Criteria.IsDefault || result.Criteria.Length != input.Criteria.Length)
                throw new GateIssue("review_evidence_gap");

            var findings = new List<StageFinding>();
            foreach (var criterion in input.Criteria)
            {
                var row = result.Criteria.SingleOrDefault(c => c.CriterionId == criterion.CriterionId);
                var ids = row == null || row.EvidenceIds.IsDefault ? [] : row.EvidenceIds.ToArray();
                var valid = ids.All(id => input.FindEvidence(id) != null) &&
                    ids.Contains(evidenceRound ? "checks" : "diff");
                var pass = valid && row?.Outcome == CriterionOutcomeValue.Supported;
                var reason = !valid ? "缺少有效证据" : pass ? "证据支持" : "证据不足或存在反例";
                findings.Add(new(criterion.CriterionId, pass, $"{reason} · {criterion.Text}", ids));
            }
            var passed = result.Finding == ReviewFindingValue.Satisfied && findings.All(f => f.Passed);
            return new("", passed, 0, StageCheck.Redact(result.Reason), Findings: findings.ToArray());
        });
    }

    private ReviewInputSnapshot Input(StageCheck[] reports, bool evidenceRound)
    {
        var criteria = snapshot.Requirements.Select((text, i) => new ReviewCriterion($"item-{i + 1}", text)).ToList();
        if (evidenceRound)
            criteria = [new("results", "核对实测结果与目标用例，确认正反向测试覆盖验收要求，引用 checks。")];
        else
        {
            criteria.Add(new("tests", "正向与负向测试是否充分。"));
            criteria.Add(new("scope", "改动是否仅限允许的文件和任务要求。"));
            criteria.Add(new("quality", "质量、性能、安全是否达到要求。"));
        }
        if (criteria.Count > 16 || criteria.Any(c => c.Text.Length > 2000))
            throw new GateIssue("review_input_too_large");

        var evidence = ImmutableArray.CreateBuilder<ReviewEvidenceItem>();
        void Add(string id, string text, int limit, EvidenceKind kind = EvidenceKind.CheckReport)
        {
            text = StageCheck.Redact(text);
            var excerpt = text.Length <= limit ? text : text[..limit];
            evidence.Add(new(id, kind, "stage", $"stage://{item.DeliverableId}/{id}", GateJson.Hash(text),
                DateTimeOffset.UtcNow, "stage", text.Length > limit, null, excerpt));
        }

        Add("delivery", delivery, 450, EvidenceKind.CallerSupplied);
        var files = string.Join('\n', snapshot.Files);
        var changes = string.Join('\n', snapshot.Diff.Split('\n').Where(line => line.StartsWith('+') ||
            line.StartsWith('-') || line.StartsWith("@@", StringComparison.Ordinal)));
        Add("diff", $"{snapshot.Commit}\n{files}\n{changes}", 2800);
        Add("checks", string.Join('\n', reports.Select(c => $"{c.Name} passed={c.Passed} {c.TrxHash}")) +
            "\n" + string.Join('\n', _policy.Checks.Where(c => snapshot.Selected.Contains(c.Id)).SelectMany(c => c.Tests)), 1200);
        Add("scopes", string.Join('\n', scopes.Length > 0 ? scopes : _policy.Checks.SelectMany(c => c.Paths)), 600);
        if (evidenceRound) Add("requirements", string.Join('\n', snapshot.Requirements), 1500);
        var contract = GateJson.Hash(GateJson.Serialize(snapshot.Requirements));
        var key = new ReviewLogicalKey(item.WorkspaceId, item.TaskId, null, item.TaskVersion, evidenceRound ? 2 : 1,
            item.DeliverableId, contract, GateJson.Hash(string.Join('|', evidence.Select(e => e.ContentHash))), _policy.Hash);
        var objective = snapshot.Title + "\n独立审查本次交付，逐项引用 " + (evidenceRound ? "checks" : "diff") + "，证据不足时明确指出。";
        // ReviewExecutor forwards controlled excerpts only for task-gate-v1. Keep within the model API's 16 KiB limit.
        if (objective.Length > 4000 || JsonSerializer.SerializeToUtf8Bytes(new
            { objective, criteria, texts = evidence.Select(e => e.ContentExcerpt) }).Length > 14000)
            throw new GateIssue("review_input_too_large");
        return new("stage-" + GateJson.Hash(GateJson.Serialize(key)), key, objective, criteria.ToImmutableArray(),
            evidence.ToImmutable(), true, [], "task-gate-v1", _policy.Hash, _policy.BudgetAccountId, deadline, _policy.ReviewActorId);
    }
}
