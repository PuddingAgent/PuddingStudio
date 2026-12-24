using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingReviews.Contracts;

namespace PuddingPlatform.Services.Tasks;

internal sealed record StageSummary(string? Commit, StageCheck[] Checks)
{
    public bool Passed => Checks.Length > 0 && Checks.All(c => c.Passed);
    internal static StageSummary Failed(string reason) => new(null, [new("preflight", false, 0, reason)]);
    internal StageSummary WithFailure(string reason) => this with { Checks = [.. Checks, new("delivery", false, 0, reason)] };

    internal string Describe()
    {
        var lines = new List<string>();
        if (Commit != null) lines.Add($"提交 {Commit}");
        foreach (var check in Checks.OrderBy(c => c.Passed))
        {
            lines.Add($"{(check.Passed ? "通过" : "失败")} {check.Name} ({check.ElapsedMs} ms)");
            if (!check.Passed || check.LogPath == null) lines.Add(check.Detail);
            if (!check.Passed && check.LogPath != null) lines.Add($"日志 {check.LogPath}");
            foreach (var finding in check.Findings ?? [])
                if (!finding.Passed) lines.Add(finding.Reason);
        }
        return string.Join('\n', lines);
    }
}

internal sealed class TaskStageCheckRunner(ITaskStageCheckProcess process, IReviewExecutor executor,
    IAgentManagementGrantChecker crew)
{
    internal static async Task<bool> CurrentAsync(PlatformDbContext db, StageDelivery item, CancellationToken ct)
    {
        var latest = await (from c in db.TaskComments
                            join d in db.TaskPostDetails on c.CommentId equals d.CommentId
                            where c.WorkspaceId == item.WorkspaceId && c.TaskId == item.TaskId && d.Deliverable
                            orderby c.Id descending select new { c.CommentId, c.CreatedAtUtc }).FirstOrDefaultAsync(ct);
        var task = await db.WorkspaceTasks.Where(t => t.WorkspaceId == item.WorkspaceId && t.TaskId == item.TaskId &&
            t.Version == item.TaskVersion).Select(t => new { t.Status, t.ActiveAssignmentId }).SingleOrDefaultAsync(ct);
        if (latest?.CommentId != item.DeliverableId || task == null || TaskStateMachine.IsTerminal(task.Status))
            return false;
        if (task.ActiveAssignmentId != null) return true;
        var grant = await TaskDiscussionService.AccessHistory(db, item.WorkspaceId, item.AuthorId)
            .FirstOrDefaultAsync(e => e.TaskId == item.TaskId, ct);
        return grant == null || grant.Granted && grant.CreatedAtUtc <= latest.CreatedAtUtc;
    }

    internal async Task<StageSummary> RunAsync(PlatformDbContext db, StageDelivery item, TaskGatePolicy policy,
        string delivery, DateTimeOffset deadline, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        if (!await CurrentAsync(db, item, ct)) return StageSummary.Failed("delivery_changed");
        var task = await db.WorkspaceTasks.AsNoTracking().SingleAsync(t => t.WorkspaceId == item.WorkspaceId &&
            t.TaskId == item.TaskId, ct);
        var plan = TaskWritePlans.Read(task.WritePlanJson);
        if (!TaskStageCheckBinding.ValidPath(policy.Worktree) || policy.BaseCommit.Length != 40 ||
            !policy.BaseCommit.All(char.IsAsciiHexDigit) || policy.Checks.Length == 0 ||
            policy.Checks.DistinctBy(c => c.Id, StringComparer.OrdinalIgnoreCase).Count() != policy.Checks.Length)
            return StageSummary.Failed("invalid_stage_policy");
        foreach (var check in policy.Checks) check.Validate();

        // A card or claim can restrict the trusted host path, never supply or redirect it.
        bool Mismatch(string? path) => path != null && !TaskStageCheckBinding.SamePath(policy.Worktree, path);
        string? peerBranch = null;
        if (Mismatch(plan?.Worktree)) return StageSummary.Failed("worktree_mismatch");
        if (task.ActiveAssignmentId != null)
        {
            var assigned = await db.TaskAssignmentAttempts.AnyAsync(a => a.WorkspaceId == item.WorkspaceId &&
                a.TaskId == item.TaskId && a.AttemptId == task.ActiveAssignmentId && a.AgentId == item.AuthorId &&
                a.ReleasedAtUtc == null, ct);
            var bound = await db.TaskExecutionBindings.Where(b => b.TaskId == item.TaskId && b.AssignmentId == task.ActiveAssignmentId)
                .OrderByDescending(b => b.Id).Select(b => b.Worktree).FirstOrDefaultAsync(ct);
            if (!assigned || Mismatch(bound)) return StageSummary.Failed("assignment_mismatch");
        }
        else
        {
            var grant = await TaskDiscussionService.AccessHistory(db, item.WorkspaceId, item.AuthorId)
                .FirstOrDefaultAsync(e => e.TaskId == item.TaskId, ct);
            if (grant != null)
            {
                if (!grant.Granted) return StageSummary.Failed("peer_access_revoked");
                var binding = await TaskStageCheckBinding.ForGrantAsync(db, item.TaskId, grant.Id, ct);
                if (binding != null)
                {
                    if (!TaskStageCheckBinding.SamePath(binding.Worktree, policy.Worktree) ||
                        !TaskStageCheckBinding.ValidBranch(binding.Branch) ||
                        plan?.Branch != null && plan.Branch != binding.Branch) return StageSummary.Failed("peer_binding_mismatch");
                    peerBranch = binding.Branch;
                }
            }
        }

        var scopes = plan?.WriteScopes?.Select(TaskWritePlans.Scope).ToArray() ?? [];
        var git = new TaskGateGit(policy);
        TaskGateSnapshot snapshot;
        try
        {
            if (peerBranch != null && !await TaskStageCheckBinding.OnBranchAsync(policy.Worktree, peerBranch, ct))
                return StageSummary.Failed("peer_branch_mismatch");
            snapshot = await git.FreezeAsync(task.Title, TaskGateStore.Requirements(task), null, ct);
            var outside = snapshot.Files.Where(f => scopes.Length != 0 && !scopes.Any(p => TaskWritePlans.Contains(p, f))).ToArray();
            if (outside.Length != 0) throw new GateIssue("write_scope", true, GateJson.Serialize(outside));
        }
        catch (Exception ex)
        {
            return new(null, [new("scope", false, watch.ElapsedMilliseconds, StageCheck.Error(ex))]);
        }

        var scope = new StageCheck("scope", true, watch.ElapsedMilliseconds, $"{snapshot.Files.Length} 个文件在允许范围内");
        var review = new TaskStageCheckReview(executor, crew, item, snapshot, scopes, delivery, deadline);
        var inspect = review.AssessAsync(db, [scope], ct);
        var machine = StageCheck.MachineAsync(snapshot, process, ct);
        await Task.WhenAll(inspect, machine);
        var results = await machine;
        var assessment = await inspect;
        var summary = new StageSummary(snapshot.Commit, [scope, .. results, assessment]);
        // The static review overlaps the build. Only ask for a second opinion on actual TRX evidence
        // when the first round can still pass.
        if (summary.Passed && !ct.IsCancellationRequested)
        {
            var evidence = await review.AssessAsync(db, results, ct);
            summary = summary with { Checks = [.. summary.Checks, evidence] };
        }
        if (ct.IsCancellationRequested) return summary.WithFailure("check_timeout");
        try
        {
            if (snapshot.Commit != await git.HeadAsync(ct) ||
                peerBranch != null && !await TaskStageCheckBinding.OnBranchAsync(policy.Worktree, peerBranch, ct))
                return summary.WithFailure("delivery_changed");
        }
        catch (Exception ex) { return summary.WithFailure(StageCheck.Error(ex)); }
        return summary;
    }
}
