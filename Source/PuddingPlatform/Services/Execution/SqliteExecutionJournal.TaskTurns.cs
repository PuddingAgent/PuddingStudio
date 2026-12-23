using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using PuddingChatScope;
using PuddingCode.Platform;
using PuddingPlatform.Data;

namespace PuddingPlatform.Services.Execution;

public sealed partial class SqliteExecutionJournal
{
    // The caller owns the SQLite write transaction. Recheck the attempt, lease and event
    // inside that transaction so a renewal, retry or normal terminal commit always wins.
    internal static async Task<long?> TryCloseInterruptedTaskTurnAsync(PlatformDbContext db,
        string commandId, string session, string turnId, string? expectedRun, long now, bool stopped,
        CancellationToken ct)
    {
        if (!ScopedSessionKey.IsTaskSession(session)) return null;
        var tx = db.Database.CurrentTransaction!.GetDbTransaction();
        var command = await db.ChatExecutionCommands.SingleOrDefaultAsync(c => c.CommandId == commandId &&
            c.SessionId == session && c.TurnId == turnId, ct);
        if (command == null || !command.AgentInstanceId.StartsWith("crew.", StringComparison.Ordinal) ||
            command.TerminalSequence != null || command.Status is "waiting_child" or "pending" ||
            // Startup expires CLI peer leases deliberately to recover the durable operation receipt.
            (command.ExecutionProviderJson != null && command.Status is "running" or "leased" &&
             command.UserMessageId.StartsWith("fabric-turn-message:", StringComparison.Ordinal)))
            return null;

        var turn = await db.ConversationTurns.SingleOrDefaultAsync(t => t.ConversationId == session &&
            t.TurnId == turnId, ct);
        if (turn != null && (turn.WorkspaceId != command.WorkspaceId || turn.CommandId != commandId ||
            turn.TerminalSequence != null || turn.Status is not ("running" or "accepted"))) return null;
        var runs = db.ExecutionRuns.Where(r => r.CommandId == commandId && r.ConversationId == session && r.TurnId == turnId);
        if (await runs.AnyAsync(r => r.CompletedAt == null && (r.Status == "waiting_child" ||
                ((r.Status == "leased" || r.Status == "running" || r.Status == "cancel_requested") &&
                 (r.LeaseUntil == null || r.LeaseUntil >= now))), ct)) return null;
        var run = await runs.OrderByDescending(r => r.Attempt).FirstOrDefaultAsync(ct);
        if ((expectedRun != null && run?.RunId != expectedRun) || run?.TerminalSequence != null) return null;
        if (command.Status == "leased" && turn?.Status != "running" && !stopped) return null;
        if (run == null && (command.LeaseUntil >= now ||
            (!stopped && command.CompletedAt == null && command.Status is not ("failed" or "cancelled")))) return null;
        if (await db.ConversationEvents.AnyAsync(e => e.ConversationId == session && e.TurnId == turnId &&
            (e.Type == ConversationEventTypes.TurnCompleted || e.Type == ConversationEventTypes.TurnFailed ||
             e.Type == ConversationEventTypes.TurnCancelled), ct)) return null;

        var failed = command.Status == "failed" || run?.Status == "failed";
        var status = failed ? "failed" : "cancelled";
        var runId = run?.RunId ?? command.RunId ?? await db.ConversationReadStates
            .Where(s => s.ConversationId == session && s.CurrentTurnId == turnId)
            .Select(s => s.CurrentRootRunId).SingleOrDefaultAsync(ct);
        var target = new JournalTarget(session, commandId, runId ?? "", command.TraceId);
        var terminal = new NewConversationEvent(Guid.NewGuid().ToString("N"),
            failed ? ConversationEventTypes.TurnFailed : ConversationEventTypes.TurnCancelled, 1,
            command.WorkspaceId, turnId, commandId, target.RunId, command.MessageId, session, turnId, null,
            JsonSerializer.SerializeToElement(new
            {
                kind = failed ? "Failed" : "Cancelled", reason = "execution_interrupted",
                errorCode = "execution_interrupted", errorMessage = "本轮执行已中断，请查看执行记录。"
            }));
        var result = await AppendJournalEventsAsync(db.Database.GetDbConnection(), tx, target, [terminal], ct);
        command.Status = status;
        command.CompletedAt ??= now;
        command.TerminalSequence = result.LastSequence;
        command.LeaseOwner = null;
        command.LeaseUntil = null;
        if (turn != null)
        {
            turn.Status = turn.TerminalKind = status;
            turn.CompletedAt ??= now;
            turn.TerminalSequence = result.LastSequence;
        }
        if (run != null)
        {
            run.Status = status;
            run.CompletedAt ??= now;
            run.TerminalSequence = result.LastSequence;
        }
        await db.SaveChangesAsync(ct);
        return result.LastSequence;
    }
}
