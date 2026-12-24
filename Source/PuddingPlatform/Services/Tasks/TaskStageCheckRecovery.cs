using Microsoft.EntityFrameworkCore;
using PuddingCode.Scheduling;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Services.Tasks;

internal sealed record TaskRecoveryEvidence(string DeliverableId, string HeadCommit, string Branch, string PolicyHash)
{
    internal static Task<TaskCommentEntity?> LatestAsync(PlatformDbContext db, string ws, string task, CancellationToken ct) =>
        (from c in db.TaskComments.AsNoTracking()
         join d in db.TaskPostDetails on c.CommentId equals d.CommentId
         where c.WorkspaceId == ws && c.TaskId == task && d.Deliverable
         orderby c.Id descending select c).FirstOrDefaultAsync(ct);

    internal static TaskGatePolicy? Policy(TaskGateOptions? options, string ws, string id)
    {
        var cards = options?.Cards.Where(c => c.WorkspaceId == ws && c.TaskId == id).Take(2).ToArray();
        return cards is [var card] ? card : null;
    }

    // Git runs before the SQLite writer transaction. Only the formal gate's configured
    // checkout is ever opened. Neither the claim nor a post grants filesystem access.
    internal static async Task<(TaskRecoveryEvidence? Evidence, string Reason)> InspectAsync(
        PlatformDbContext db, TaskExecutionTrackingDecision decision, TaskGatePolicy? policy, CancellationToken ct)
    {
        if (policy == null || policy.AuthorId != decision.AgentId || !TaskStageCheckBinding.ValidPath(policy.Worktree))
            return (null, "未找到与本卡和执行人匹配的可信验收工作树。");
        var post = await LatestAsync(db, decision.WorkspaceId, decision.TaskId, ct);
        if (post == null || post.AuthorKind != TaskCommentAuthorKind.Agent || post.AuthorId != policy.AuthorId)
            return (null, "缺少当前执行人发布的最新交付帖。");
        var receipt = TaskDeliveryReceipt.Parse(post.Content);
        if (receipt.HeadCommit is not { Length: 40 } head || receipt.Branch is not { } branch)
            return (null, "请在交付帖中写明分支和完整的 40 位提交号。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            policy.Validate();
            if (!await TaskStageCheckBinding.OnBranchAsync(policy.Worktree, branch, timeout.Token))
                return (null, "交付分支与工作树不一致。");
            var git = new TaskGateGit(policy);
            if (head != await git.HeadAsync(timeout.Token) || head == policy.BaseCommit ||
                await GateProcess.ExecuteAsync("git", policy.Worktree, Stream.Null, timeout.Token,
                    "--no-optional-locks", "--no-replace-objects", "merge-base", "--is-ancestor", policy.BaseCommit, head) != 0)
                return (null, "交付提交与工作树最新提交或验收基线不符。");
            return (new(post.CommentId, head, branch, policy.Hash), "");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is GateIssue or IOException or System.ComponentModel.Win32Exception or OperationCanceledException
                or UnauthorizedAccessException or ArgumentException)
        {
            return (null, "无法核验验收配置或 Git 状态，请检查工作树是否干净、可读且基线有效。");
        }
    }

    internal async Task<bool> MatchesAsync(PlatformDbContext db, TaskGatePolicy policy, WorkspaceTaskEntity task,
        TaskAssignmentAttemptEntity assignment, TaskExecutionBindingEntity binding, ExecutionRunEntity run, CancellationToken ct)
    {
        var post = await LatestAsync(db, task.WorkspaceId, task.TaskId, ct);
        if (post == null || post.CommentId != DeliverableId || post.AuthorKind != TaskCommentAuthorKind.Agent ||
            post.AuthorId != assignment.AgentId || assignment.AgentId != policy.AuthorId || policy.Hash != PolicyHash ||
            post.CreatedAtUtc < (assignment.ActiveAtUtc ?? assignment.CreatedAtUtc) || post.CreatedAtUtc < binding.BoundAtUtc ||
            run.Attempt > 1 && run.StartedAt == null ||
            post.CreatedAtUtc < binding.StartedAtUtc || post.CreatedAtUtc.ToUnixTimeMilliseconds() < run.StartedAt ||
            run.CompletedAt == null || post.CreatedAtUtc.ToUnixTimeMilliseconds() > run.CompletedAt)
            return false;
        var receipt = TaskDeliveryReceipt.Parse(post.Content);
        var plan = TaskWritePlans.Read(task.WritePlanJson);
        return receipt.HeadCommit == HeadCommit && receipt.Branch == Branch &&
            (binding.Worktree == null || TaskStageCheckBinding.SamePath(binding.Worktree, policy.Worktree)) &&
            (binding.Branch == null || binding.Branch == Branch) &&
            (plan?.Worktree == null || TaskStageCheckBinding.SamePath(plan.Worktree, policy.Worktree)) &&
            (plan?.Branch == null || plan.Branch == Branch);
    }
}
