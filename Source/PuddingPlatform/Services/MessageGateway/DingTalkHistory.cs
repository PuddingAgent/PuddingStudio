using Microsoft.EntityFrameworkCore;
using PuddingCode.Platform;
using PuddingCode.Models;
using PuddingPlatform.Data;

namespace PuddingAgent.Services;

public sealed class DingTalkHistory(PlatformDbContext db)
{
    public sealed record Terminal(string Type, string Payload);

    public Task<Terminal?> FindTerminalAsync(string session, string turn, CancellationToken ct) =>
        db.ConversationEvents.AsNoTracking().Where(e => e.ConversationId == session &&
            e.TurnId == turn && (e.Type == ConversationEventTypes.TurnCompleted ||
            e.Type == ConversationEventTypes.TurnCancelled || e.Type == ConversationEventTypes.TurnFailed))
            .Select(e => new Terminal(e.Type, e.Payload)).SingleOrDefaultAsync(ct);

    public Task<Dictionary<string, string>> ReadRepliesAsync(string session,
        string workspace, string agent, string[] priorIds, CancellationToken ct)
    {
        return (from command in db.ChatExecutionCommands.AsNoTracking()
            join evt in db.ConversationEvents.AsNoTracking() on command.CommandId equals evt.CommandId
            where command.SessionId == session && command.WorkspaceId == workspace &&
                  command.AgentInstanceId == agent && priorIds.Contains(command.UserMessageId) &&
                  evt.ConversationId == session && evt.Type == ConversationEventTypes.TurnCompleted
            select new { command.UserMessageId, evt.Payload }).ToDictionaryAsync(p => p.UserMessageId, p => p.Payload, ct);
    }
}
