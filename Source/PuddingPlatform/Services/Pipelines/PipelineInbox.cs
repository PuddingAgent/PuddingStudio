using Microsoft.EntityFrameworkCore;
using PuddingPlatform.Data;
using PuddingPlatform.Services.Tasks;
using System.Data.Common;

namespace PuddingPlatform.Services.Pipelines;

public sealed record TaskInboxChoice(string TaskId, int ExpectedVersion, string Kind, int ExpectedAttempt,
    long ExpectedUpdatedAt, string Action, string? Answer = null);

internal sealed class PipelineInbox(TaskPipelineContext pipeline)
{
    // Re-read the personal request under the SAME writer lock as the approved transition.
    // Another reader, a newer question on the same attempt or an ended task must never match.
    internal sealed record InboxGuard(TaskInboxReader Inbox, string Workspace, string Run, string Node,
        string Actor, TaskInboxChoice Choice)
    {
        internal async Task VerifyAsync(PlatformDbContext db, DbTransaction tx, CancellationToken ct)
        {
            await db.Database.UseTransactionAsync(tx, ct);
            var current = await Inbox.ReadSnapshotAsync(db, Workspace, Actor, false, Choice.TaskId, ct);
            var row = current.Items.SingleOrDefault();
            if (!current.IsComplete || row == null || row.Version != Choice.ExpectedVersion ||
                !row.Requests.Any(r => r.Kind == Choice.Kind && r.RunId == Run && r.NodeId == Node &&
                    r.Attempt == Choice.ExpectedAttempt && r.SinceUtc.ToUnixTimeMilliseconds() == Choice.ExpectedUpdatedAt &&
                    (Choice.Action != "retry" || r.CanRetry)))
                throw new InvalidOperationException("这项请求已更新，请重新确认。");
        }
    }

    internal Task ConfirmAsync(TaskInboxReader inbox, string workspace, string run, string node, string actor,
        TaskInboxChoice choice, CancellationToken ct)
    {
        var guard = new InboxGuard(inbox, workspace, run, node, actor, choice);
        return (choice.Kind, choice.Action) switch
        {
            ("start" or "handoff", "approve") =>
                pipeline.Intervention.ApproveNodeCoreAsync(run, node, null, null, actor, guard, ct),
            ("start" or "handoff", "reject") =>
                pipeline.Intervention.RejectNodeCoreAsync(run, node, "请调整方案后重新提交。", actor, guard, ct),
            ("reply", "reply") when !string.IsNullOrWhiteSpace(choice.Answer) && choice.Answer.Length <= 2000 =>
                pipeline.Intervention.SendMessageToNodeAgentCoreAsync(run, node, choice.Answer, true, actor, "user", guard, ct),
            ("decision", "retry") =>
                pipeline.Intervention.SendMessageToNodeAgentCoreAsync(run, node, "请从失败的这一步重新尝试。", true, actor, "user", guard, ct),
            _ => throw new InvalidOperationException("无法应用该选项，请刷新。")
        };
    }
}
