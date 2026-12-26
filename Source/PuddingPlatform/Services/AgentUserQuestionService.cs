using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PuddingChatScope;
using PuddingCode.Abstractions;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.AgentChat;

namespace PuddingPlatform.Services;

internal sealed class QuestionAlreadyAnsweredException : Exception;
internal sealed class QuestionAgentUnavailableException : Exception;
public sealed record QuestionAnswerReceipt(string QuestionId, string Status, string DeliveryState,
    string TargetSessionId, string DeliveredMessageId);
public sealed record QuestionAnswerConflict(string? ResolvedByClient, DateTimeOffset? ResolvedAtUtc)
{
    public string Code => "already_resolved";
    public string ErrorCode => Code;
}

public sealed class AgentUserQuestionService(PlatformDbContext db, IWorkspaceAgentCatalog agents,
    ISessionRepository sessions, IScopedChatSessionService scopedChat, IConversationAcceptanceStore acceptance,
    IInternalEventBus events, ILogger<AgentUserQuestionService> logger, ChannelDevelopmentTrust? trust = null)
    : IAgentUserQuestionDispatcher, IAgentUserQuestionStore
{
    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;

    public async Task<QuestionDispatched> AskAsync(QuestionOrigin origin, AskUserQuestionArgs args, CancellationToken ct)
    {
        var items = AgentQuestionForm.Validate(args);
        if (origin.SourceKind is not ("api" or "cli") || string.IsNullOrWhiteSpace(origin.UserId) ||
            string.IsNullOrWhiteSpace(origin.SessionId) || string.IsNullOrWhiteSpace(origin.AgentId) ||
            await WorkspaceAccessQuery.FindUserTypeAsync(db, origin.WorkspaceId, origin.UserId,
                WorkspaceAccessPolicy.Write, ct) is null)
            throw new UnauthorizedAccessException("当前会话没有可接收并回复问题的工作区用户。");

        var taskId = origin.TaskId;
        if (ScopedSessionKey.IsTaskSession(origin.SessionId))
        {
            var session = await sessions.GetAsync(origin.SessionId, ct);
            taskId = session?.PrincipalId;
            if (taskId == null || !await scopedChat.CanAccessAsync(new(origin.WorkspaceId, origin.UserId,
                    SessionScope.TaskBound, origin.AgentId, taskId), origin.SessionId, ChatOperation.Submit, ct))
                throw new UnauthorizedAccessException("当前任务会话不可用。");
        }
        var agent = (await agents.ListAgentsAsync(origin.WorkspaceId, ct)).FirstOrDefault(a => a.AgentId == origin.AgentId);
        var row = new AgentUserQuestionEntity
        {
            QuestionId = "qst_" + Guid.NewGuid().ToString("N"),
            WorkspaceId = origin.WorkspaceId, OwnerUserId = origin.UserId, AgentId = origin.AgentId,
            AgentName = agent?.DisplayName ?? agent?.Name ?? origin.AgentId, AgentSourceKind = origin.SourceKind,
            SessionId = origin.SessionId, TaskId = taskId, Title = args.Title.Trim(),
            Description = args.Description.Trim(), ImagesJson = JsonSerializer.Serialize(args.Images ?? [], Json),
            QuestionsJson = JsonSerializer.Serialize(items, Json), CreatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        };
        db.AgentUserQuestions.Add(row);
        await db.SaveChangesAsync(ct);
        await NotifyAsync("question.created", row);
        return new(row.QuestionId);
    }

    private IQueryable<AgentUserQuestionEntity> Visible(string user, WorkspaceAccessPolicy level)
    {
        var workspaces = WorkspaceAccessQuery.FilterAccessibleWorkspaces(db, user, level)
            .Where(w => w.IsEnabled).Select(w => w.WorkspaceId);
        return db.AgentUserQuestions.AsNoTracking()
            .Where(q => q.OwnerUserId == user && workspaces.Contains(q.WorkspaceId));
    }

    public async Task<IReadOnlyList<AgentQuestionDto>> ListAsync(string userId, string? workspaceId,
        string status, CancellationToken ct)
    {
        var query = Visible(userId, WorkspaceAccessPolicy.ReadOnly).Where(q => q.Status == status);
        if (!string.IsNullOrWhiteSpace(workspaceId)) query = query.Where(q => q.WorkspaceId == workspaceId);
        var rows = await query.OrderByDescending(q => q.CreatedAtUtc).ThenBy(q => q.QuestionId).ToListAsync(ct);
        var cards = new List<AgentQuestionDto>(rows.Count);
        foreach (var row in rows)
            if (await CanAccessTaskAsync(row, ChatOperation.History, ct)) cards.Add(Card(row));
        return cards;
    }

    public async Task<AgentQuestionDto?> GetAsync(string userId, string questionId, CancellationToken ct)
    {
        var row = await Visible(userId, WorkspaceAccessPolicy.ReadOnly).SingleOrDefaultAsync(q => q.QuestionId == questionId, ct);
        return row != null && await CanAccessTaskAsync(row, ChatOperation.History, ct) ? Card(row) : null;
    }

    private Task<bool> CanAccessTaskAsync(AgentUserQuestionEntity row, ChatOperation operation, CancellationToken ct) =>
        ScopedSessionKey.IsTaskSession(row.SessionId)
            ? scopedChat.CanAccessAsync(new(row.WorkspaceId, row.OwnerUserId, SessionScope.TaskBound, row.AgentId,
                row.TaskId), row.SessionId, operation, ct)
            : Task.FromResult(true);

    private static AgentQuestionDto Card(AgentUserQuestionEntity q) =>
        new(q.QuestionId, q.WorkspaceId, q.AgentId, q.AgentName, q.AgentSourceKind, q.SessionId, q.TaskId,
            q.Title, q.Description, JsonSerializer.Deserialize<QuestionImage[]>(q.ImagesJson, Json)!,
            JsonSerializer.Deserialize<QuestionItem[]>(q.QuestionsJson, Json)!, q.Status,
            DateTimeOffset.FromUnixTimeMilliseconds(q.CreatedAtUtc), ResolvedAt(q), q.ResolvedByClient,
            q.DeliveryState, q.DeliveredMessageId);

    private static DateTimeOffset? ResolvedAt(AgentUserQuestionEntity q) =>
        q.AnsweredAtUtc is long ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null;

    public async Task<(QuestionAnswerReceipt? Receipt, QuestionAnswerConflict? Conflict)> AnswerAsync(
        string user, string questionId, string client, QuestionAnswerRequest answer, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(answer.IdempotencyKey) || answer.IdempotencyKey.Length > 256)
            throw new ArgumentException("请提供本次提交的唯一编号。");

        var row = await Visible(user, WorkspaceAccessPolicy.Write).SingleOrDefaultAsync(q => q.QuestionId == questionId, ct);
        if (row is null || !await CanAccessTaskAsync(row, ChatOperation.Submit, ct)) return default;
        if (row.Status != "pending") return Result(row);

        var content = AgentQuestionForm.Format(Card(row), answer);
        var agent = await agents.FindChatAgentAsync(row.WorkspaceId, row.AgentId, ct);
        if (agent?.Identity is not { Enabled: true, Frozen: false, ReclaimedAtUtc: null })
            throw new QuestionAgentUnavailableException();

        var session = await sessions.GetAsync(row.SessionId, ct);
        if (session is null || session.WorkspaceId != row.WorkspaceId || session.Status == SessionStatus.Frozen ||
            (!AgentMainSessionResolver.IsWorkspaceMain(session, row.WorkspaceId, row.AgentId) && session.OwnerUserId != user))
            throw new QuestionAgentUnavailableException();

        var messageId = Guid.NewGuid().ToString("N");
        var metadata = new Dictionary<string, string> { [ChannelDevelopmentTrust.WebIngress] = "true" };
        if (trust != null && session.AgentInstanceId == row.AgentId && session.PrincipalKind is not ("channel" or "bound-channel"))
            metadata[ChannelDevelopmentTrust.Receipt] = trust.Issue(new(row.WorkspaceId, row.AgentId, row.SessionId,
                messageId, user, user, new(ChannelDevelopmentTrust.Web, "pudding", row.WorkspaceId, user, false)));
        var accepted = false;
        try
        {
            await acceptance.AcceptBatchAsync(new()
            {
                ClientRequestId = "question-answer-" + Guid.NewGuid().ToString("N"), ClientMessageId = messageId,
                Metadata = metadata,
                Recipients = new() { Type = "agent", AgentIds = [row.AgentId] },
                Content = [new() { Type = "text", Text = content }],
                QuestionAnswer = new(questionId, row.AgentSourceKind, client, answer)
            }, row.WorkspaceId, row.SessionId, user, ct);
            accepted = true;
        }
        catch (QuestionAlreadyAnsweredException)
        {
            // Another request committed while this one was validating. Read its actual receipt.
        }

        var resolved = await db.AgentUserQuestions.AsNoTracking().SingleAsync(q => q.QuestionId == questionId, CancellationToken.None);
        if (accepted)
        {
            await NotifyAsync("question.answered", resolved);
            await NotifyAsync("attention.resolved", resolved);
        }
        return Result(resolved);

        (QuestionAnswerReceipt?, QuestionAnswerConflict?) Result(AgentUserQuestionEntity q) =>
            q.Status == "answered" && q.ResolvedByUserId == user && q.IdempotencyKey == answer.IdempotencyKey
                ? (new(q.QuestionId, q.Status, q.DeliveryState!, q.SessionId, q.DeliveredMessageId!), null)
                : (null, new(q.ResolvedByClient, ResolvedAt(q)));
    }

    // Called inside the acceptance transaction, before this turn's command is added.
    internal static async Task ResolveAsync(PlatformDbContext db, QuestionAnswerCheckpoint checkpoint,
        string workspace, string session, string agent, string user, string messageId, long now, CancellationToken ct)
    {
        var busy = await db.ChatExecutionCommands.AnyAsync(c => c.WorkspaceId == workspace &&
            (c.SessionId == session || c.AgentInstanceId == agent) &&
            (c.Status == "pending" || c.Status == "leased" || c.Status == "running" || c.Status == "cancel_requested"), ct);
        var answerJson = JsonSerializer.Serialize(checkpoint.Answer, Json);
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

    private async Task NotifyAsync(string type, AgentUserQuestionEntity row)
    {
        try
        {
            await events.PublishAsync(new InternalEvent
            {
                Type = type, WorkspaceId = row.WorkspaceId, AgentId = row.AgentId, SessionId = row.SessionId,
                Metadata = new() { ["userId"] = row.OwnerUserId },
                Payload = new { questionId = row.QuestionId, itemId = row.QuestionId, itemType = "question",
                    status = row.Status, agentId = row.AgentId, resolvedByClient = row.ResolvedByClient,
                    resolvedAtUtc = ResolvedAt(row) }
            });
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not publish {EventType} for {QuestionId} after commit", type, row.QuestionId);
        }
    }
}
