using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingPlatform.Data;

namespace PuddingPlatform.Services;

internal sealed class QuestionAlreadyAnsweredException : Exception;
internal sealed class QuestionAgentUnavailableException : Exception;

internal static class QuestionAnswerWrites
{
    // Called inside the acceptance transaction, before this turn's command is added.
    internal static async Task ResolveAsync(PlatformDbContext db, QuestionAnswerCheckpoint checkpoint,
        string workspace, string session, string agent, string user, string messageId, long now, CancellationToken ct)
    {
        var busy = await db.ChatExecutionCommands.AnyAsync(c => c.WorkspaceId == workspace &&
            (c.SessionId == session || c.AgentInstanceId == agent) &&
            (c.Status == "pending" || c.Status == "leased" || c.Status == "running" || c.Status == "cancel_requested"), ct);
        var answerJson = JsonSerializer.Serialize(checkpoint.Answer, JsonSerializerOptions.Web);
        var changed = await db.AgentUserQuestions.Where(q => q.QuestionId == checkpoint.QuestionId &&
                q.OwnerUserId == user && q.WorkspaceId == workspace && q.SessionId == session &&
                q.AgentId == agent && q.Status == "pending")
            .ExecuteUpdateAsync(set => set
                .SetProperty(q => q.Status, "answered")
                .SetProperty(q => q.AnswerJson, answerJson)
                .SetProperty(q => q.IdempotencyKey, checkpoint.Answer.IdempotencyKey)
                .SetProperty(q => q.ResolvedByClient, checkpoint.Client)
                .SetProperty(q => q.ResolvedByUserId, user)
                .SetProperty(q => q.AnsweredAtUtc, now)
                .SetProperty(q => q.DeliveryState, busy ? "queued" : "woken")
                .SetProperty(q => q.DeliveredMessageId, messageId), ct);
        if (changed != 1) throw new QuestionAlreadyAnsweredException();
    }
}
