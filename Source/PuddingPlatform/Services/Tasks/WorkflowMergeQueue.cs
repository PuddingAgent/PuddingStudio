using System.Text;
using Microsoft.EntityFrameworkCore;
using PuddingPipelineRouting;
using PuddingPlatform.Data;
using PuddingPlatform.Services.Pipelines;

namespace PuddingPlatform.Services.Tasks;

// One local integration lane. The durable backlog is the set of claimed HG-3 jobs with a
// completed review. Long-running incremental checks never hold a SQLite writer lock.
internal static class WorkflowMergeQueue
{
    private static readonly SerialMergeQueue Lane = new();

    // Publish only an exact, independently verified commit on a host-issued checkout.
    internal static Task ArchiveAsync(string root, string target, string commit, bool push,
        Func<CancellationToken, Task> validate, Func<CancellationToken, Task> cleanup, CancellationToken ct) =>
        Lane.RunAsync(async token =>
        {
            if (!TaskStageCheckBinding.ValidBranch(target) || commit.Length is not (40 or 64) || !commit.All(char.IsAsciiHexDigit))
                throw new GateIssue("merge_invalid_candidate");
            await validate(token);
            var repo = new MergeRepository(root, target);
            var tip = await repo.TipAsync(token);
            if (!await repo.ContainsAsync(commit, tip, token))
                await repo.FastForwardAsync(tip, commit, token);
            if (push)
                await MergeRepository.ReadAsync(root, token, "push", "origin", commit + ":refs/heads/" + target);
            await cleanup(token);
        }, ct);

    internal static Task RunAsync(IDbContextFactory<PlatformDbContext> factory, TaskGateMachine machine,
        TaskGateLease lease, WorkflowWait wait, TaskGateSnapshot snapshot, string branch,
        Func<PreparedMerge, Task> commit, CancellationToken ct) =>
        Lane.RunAsync(async token =>
        {
            var repo = new MergeRepository(snapshot.Policy.Worktree, branch);
            var tip = await repo.TipAsync(token);
            await using var db = await factory.CreateDbContextAsync(token);
            var previous = await db.Database.SqlQuery<string>($"""
                SELECT candidate Value FROM workflow_merges WHERE gate={lease.Id} AND original={snapshot.Commit}
                  AND branch={branch} AND run={wait.RunId}
                """).SingleOrDefaultAsync(token);
            // Git may have advanced immediately before a crash/rollback of the task transaction.
            if (previous != null && await repo.ContainsAsync(previous, tip, token))
            {
                await commit(new(repo, tip, previous, true));
                return;
            }
            if (!await repo.ContainsAsync(snapshot.Policy.BaseCommit, tip, token))
                throw new GateIssue("merge_base_diverged", true, tip);
            var candidate = await repo.RebaseAsync(snapshot, tip, token);
            var incremental = snapshot with { Commit = candidate };
            var reports = new List<GateMachineEvidence>();
            foreach (var id in snapshot.Selected)
            {
                var check = snapshot.Policy.Checks.Single(c => c.Id == id);
                var evidence = await machine.RunAsync(lease.Id + "-merge", incremental, check, token);
                if (evidence.Report.Failure is { } code)
                    throw new GateIssue(code, true, GateJson.Serialize(new { tip, candidate, evidence.Report }));
                reports.Add(evidence);
            }
            // Store the exact candidate and TRX bytes before publishing. Replays never identify a
            // previous merge by branch name, patch text or a message supplied by a worker.
            if (!await TaskGateQueue.WriteAsync(factory, lease, d => d.Database.ExecuteSqlAsync($"""
                INSERT INTO workflow_merges(gate,run,branch,original,tip,candidate,reports)
                VALUES({lease.Id},{wait.RunId},{branch},{snapshot.Commit},{tip},{candidate},{GateJson.Serialize(reports)})
                ON CONFLICT(gate) DO UPDATE SET tip=excluded.tip,candidate=excluded.candidate,reports=excluded.reports
                WHERE merged IS NULL AND original=excluded.original AND branch=excluded.branch
                """, token), token)) return;
            await commit(new(repo, tip, candidate, false));
        }, ct);

    internal sealed class PreparedMerge(MergeRepository repo, string tip, string candidate, bool recovering)
    {
        internal async Task PublishAsync(PlatformDbContext db, TaskGateLease lease, CancellationToken ct)
        {
            if (await db.Database.ExecuteSqlAsync($"""
                UPDATE workflow_merges SET merged={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}
                WHERE gate={lease.Id} AND candidate={candidate} AND merged IS NULL
                """, ct) != 1) throw new GateIssue("merge_receipt_stale");
            if (await repo.TipAsync(ct) != tip) throw new IOException("Integration branch advanced.");
            if (!recovering) await repo.FastForwardAsync(tip, candidate, ct);
        }
    }

    internal sealed class MergeRepository(string root, string branch)
    {
        private string Target => "refs/heads/" + branch;

        private static async Task<(int Code, string Text)> GitAsync(string cwd, CancellationToken ct, params string[] args)
        {
            using var buffer = new MemoryStream();
            var code = await GateProcess.ExecuteAsync("git", cwd, buffer, ct,
                ["--no-replace-objects", "-c", "core.hooksPath=/dev/null", "-c", "core.fsmonitor=false",
                 "-c", "commit.gpgSign=false", "-c", "rerere.enabled=false", "-c", "rebase.updateRefs=false",
                 "-c", "user.name=Pudding Workflow", "-c", "user.email=workflow@localhost", .. args]);
            return (code, Encoding.UTF8.GetString(buffer.ToArray()).TrimEnd('\r', '\n'));
        }

        internal static async Task<string> ReadAsync(string cwd, CancellationToken ct, params string[] args)
        {
            var result = await GitAsync(cwd, ct, args);
            return result.Code == 0 ? result.Text : throw new GateIssue("merge_git_unavailable");
        }

        internal Task<string> TipAsync(CancellationToken ct) => ReadAsync(root, ct, "rev-parse", "--verify", Target + "^{commit}");

        internal async Task<bool> ContainsAsync(string ancestor, string head, CancellationToken ct) =>
            (await GitAsync(root, ct, "merge-base", "--is-ancestor", ancestor, head)).Code == 0;

        internal async Task<string> RebaseAsync(TaskGateSnapshot snapshot, string tip, CancellationToken ct)
        {
            var basis = snapshot.Policy.BaseCommit;
            if (tip == basis) return snapshot.Commit;
            var path = Path.Combine(Path.GetTempPath(), "pudding-rebase-" + Guid.NewGuid().ToString("N"));
            await ReadAsync(root, ct, "worktree", "add", "--detach", path, snapshot.Commit);
            try
            {
                var result = await GitAsync(path, ct, "rebase", "--no-autostash", "--onto", tip, basis);
                if (result.Code != 0)
                {
                    var conflicts = await ReadAsync(path, ct, "diff", "--name-only", "--diff-filter=U", "-z");
                    if (conflicts.Length == 0) throw new GateIssue("merge_rebase_failed");
                    throw new GateIssue("merge_conflict", true, GateJson.Serialize(new { tip,
                        files = conflicts.Split('\0', StringSplitOptions.RemoveEmptyEntries) }));
                }
                var candidate = await ReadAsync(path, ct, "rev-parse", "HEAD");
                var files = (await ReadAsync(path, ct, "diff", "--no-renames", "--name-only", "-z", tip, candidate, "--"))
                    .Split('\0', StringSplitOptions.RemoveEmptyEntries);
                if (!await ContainsAsync(tip, candidate, ct) || !files.SequenceEqual(snapshot.Files))
                    throw new GateIssue("merge_scope_changed", true, GateJson.Serialize(new { tip, files }));
                return candidate;
            }
            finally
            {
                // Only this detached scratch checkout is disposable. Never reset the author's branch.
                await ReadAsync(root, CancellationToken.None, "worktree", "remove", "--force", path);
            }
        }

        internal async Task FastForwardAsync(string tip, string candidate, CancellationToken ct)
        {
            if (!await ContainsAsync(tip, candidate, ct)) throw new GateIssue("merge_non_fast_forward");
            if ((await GitAsync(root, ct, "symbolic-ref", "-q", "HEAD")).Text == Target)
            {
                if ((await ReadAsync(root, ct, "status", "--porcelain", "-z")).Length != 0)
                    throw new GateIssue("merge_target_dirty");
                if (await TipAsync(ct) != tip) throw new IOException("Integration branch advanced.");
                await ReadAsync(root, ct, "merge", "--ff-only", "--no-autostash", "--no-overwrite-ignore", candidate);
            }
            else
            {
                var trees = await ReadAsync(root, ct, "worktree", "list", "--porcelain", "-z");
                if (trees.Split('\0').Contains("branch " + Target)) throw new GateIssue("merge_target_checked_out_elsewhere");
                await ReadAsync(root, ct, "update-ref", Target, candidate, tip);
            }
            if (await TipAsync(ct) != candidate) throw new IOException("Integration ref changed.");
        }
    }
}
