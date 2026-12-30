using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Platform;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Dtos;

namespace PuddingPlatform.Services.AgentChat;

/// <summary>Builds Agent contact-list status from the canonical Conversation Event Store.</summary>
public interface IAgentRunProjectionService
{
    Task<IReadOnlyList<AgentStatusProjection>> GetWorkspaceAgentStatusesAsync(
        string workspaceId,
        string ownerUserId,
        CancellationToken ct);
}

/// <summary>Workspace status projection for resident agent main sessions.</summary>
public sealed class AgentRunProjectionService(
    PlatformApiClient api,
    WorkspaceAgentFileService workspaceAgentFileService,
    SessionRedirectStore redirectStore,
    IRunActivityQueries db) : IAgentRunProjectionService
{
    private const string DefaultOwnerUserId = "single-user";
    private static readonly TimeSpan ActiveRunStaleAfter = TimeSpan.FromMinutes(5);
    private static readonly string[] LifecycleEventTypes =
    [
        ConversationEventTypes.TurnStarted,
        ConversationEventTypes.MessageStarted,
        ConversationEventTypes.MessageContentAppended,
        ConversationEventTypes.MessageThinkingSummaryAppended,
        ConversationEventTypes.ToolCallRequested,
        ConversationEventTypes.ToolCallCompleted,
        ConversationEventTypes.ToolCallFailed,
        ConversationEventTypes.TurnCompleted,
        ConversationEventTypes.TurnFailed,
        ConversationEventTypes.TurnCancelled,
        ConversationEventTypes.RunLeaseLost,
        ConversationEventTypes.ErrorRecorded,
    ];

    public async Task<IReadOnlyList<AgentStatusProjection>> GetWorkspaceAgentStatusesAsync(
        string workspaceId,
        string ownerUserId,
        CancellationToken ct)
    {
        ownerUserId = NormalizeOwnerUserId(ownerUserId);

        var allWorkspaceSessions = await api.GetSessionsAsync(workspaceId, ct);
        var agents = await workspaceAgentFileService.ListAgentsAsync(workspaceId, ct);
        var projectedSessions = new List<(WorkspaceAgentDto Agent, SessionRecord? Session)>();
        foreach (var agent in agents)
        {
            projectedSessions.Add((agent, await AgentMainSessionResolver.ResolveFromListAsync(
                api.GetSessionAsync, redirectStore, workspaceId,
                agent.AgentId,
                agent.MainSessionId,
                allWorkspaceSessions,
                ct)));
        }

        var conversationIds = projectedSessions
            .Select(item => item.Session?.SessionId)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .Cast<string>()
            .ToList();

        var eventHeads = await LoadEventHeadsAsync(db, conversationIds, ct, workspaceId);

        return projectedSessions
            .Select(item =>
            {
                var session = item.Session;
                var conversationId = session?.SessionId ?? "";
                eventHeads.TryGetValue(conversationId, out var heads);
                var latestEvent = heads.Latest;
                var latestLifecycleEvent = heads.Lifecycle;
                var status = session is null ? "idle" : MapStatus(session.Status, latestLifecycleEvent);

                return new AgentStatusProjection(
                    workspaceId,
                    ownerUserId,
                    item.Agent.AgentId,
                    conversationId,
                    status,
                    status == "running" ? latestLifecycleEvent?.RunId : null,
                    session?.Title ?? item.Agent.DisplayName ?? item.Agent.Name ?? "",
                    0,
                    latestEvent?.Sequence ?? 0,
                    latestEvent is null
                        ? session?.LastActiveAt ?? item.Agent.UpdatedAt
                        : ParseOccurredAt(latestEvent.OccurredAt));
            })
            .ToList();
    }

    internal enum RunActivity { Recent, Quiet, Stale }

    internal sealed record EventHead(long Sequence, string Type, string? RunId, string OccurredAt, string TurnId)
    {
        internal RunActivity Activity { get; init; }
    }

    // A quiet tool can outlive the event freshness window. Only the exact live
    // attempt keeps it visible. Never advance the event clock on a lease renewal.
    internal static async Task<RunActivity> GetActivityAsync(IRunActivityQueries db, string conversationId,
        string turnId, string? runId, DateTimeOffset updatedAt, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        if (now - updatedAt <= ActiveRunStaleAfter) return RunActivity.Recent;
        if (string.IsNullOrWhiteSpace(runId)) return RunActivity.Stale;
        var nowMs = now.ToUnixTimeMilliseconds();
        var live = await db.ExecutionRuns.AnyAsync(r =>
            r.RunId == runId && r.ConversationId == conversationId && r.TurnId == turnId &&
            (r.Status == "running" || r.Status == "cancel_requested") &&
            r.LeaseUntil > nowMs && r.CompletedAt == null && r.TerminalSequence == null, ct);
        return live ? RunActivity.Quiet : RunActivity.Stale;
    }

    internal static async Task<Dictionary<string, (EventHead? Latest, EventHead? Lifecycle)>> LoadEventHeadsAsync(
        IRunActivityQueries db, IReadOnlyList<string> conversationIds, CancellationToken ct, string? workspaceId = null)
    {
        var result = new Dictionary<string, (EventHead?, EventHead?)>(StringComparer.Ordinal);
        foreach (var conversationId in conversationIds.Distinct(StringComparer.Ordinal))
        {
            // One indexed reverse seek per main conversation, usually one row. GroupBy/First
            // translates into ROW_NUMBER over the entire history and reads large payloads
            // on every status poll. Keep only the fields this projection actually consumes.
            var events = db.ConversationEvents.AsNoTracking()
                .Where(e => e.ConversationId == conversationId);
            if (workspaceId is not null)
                events = events.Where(e => e.WorkspaceId == workspaceId);
            var latest = await events.OrderByDescending(e => e.Sequence)
                .Select(e => new EventHead(e.Sequence, e.Type, e.RunId, e.OccurredAt, e.TurnId))
                .FirstOrDefaultAsync(ct);
            var lifecycle = latest;
            if (latest is not null && !LifecycleEventTypes.Contains(latest.Type))
            {
                lifecycle = await events.Where(e => LifecycleEventTypes.Contains(e.Type))
                    .OrderByDescending(e => e.Sequence)
                    .Select(e => new EventHead(e.Sequence, e.Type, e.RunId, e.OccurredAt, e.TurnId))
                    .FirstOrDefaultAsync(ct);
            }
            if (lifecycle is not null && !IsTerminalEvent(lifecycle.Type) &&
                lifecycle.Type != ConversationEventTypes.ErrorRecorded)
            {
                var activity = await GetActivityAsync(db, conversationId, lifecycle.TurnId, lifecycle.RunId,
                    ParseOccurredAt(lifecycle.OccurredAt), ct);
                if (activity != RunActivity.Recent) lifecycle = lifecycle with { Activity = activity };
            }
            result[conversationId] = (latest, lifecycle);
        }
        return result;
    }

    // The coordinator records the accepted task on turn.started. Avoid projecting
    // session titles (which may contain private text) or bindings from earlier runs.
    internal static async Task<string?> LoadTaskIdAsync(IRunActivityQueries db, string workspaceId,
        string sessionId, EventHead head, CancellationToken ct)
    {
        var payload = await db.ConversationEvents.AsNoTracking()
            .Where(e => e.WorkspaceId == workspaceId && e.ConversationId == sessionId &&
                        e.TurnId == head.TurnId && e.RunId == head.RunId && e.Type == ConversationEventTypes.TurnStarted)
            .Select(e => e.Payload)
            .FirstOrDefaultAsync(ct);
        if (string.IsNullOrWhiteSpace(payload))
            return null;

        try
        {
            using var json = JsonDocument.Parse(payload);
            if (json.RootElement.ValueKind != JsonValueKind.Object ||
                !json.RootElement.TryGetProperty("taskId", out var task) || task.ValueKind != JsonValueKind.String)
                return null;
            var id = task.GetString();
            return string.IsNullOrWhiteSpace(id) ? null : id;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string NormalizeOwnerUserId(string? ownerUserId)
        => string.IsNullOrWhiteSpace(ownerUserId) || ownerUserId == "admin"
            ? DefaultOwnerUserId
            : ownerUserId;

    internal static string MapStatus(
        SessionStatus sessionStatus,
        EventHead? latestLifecycleEvent)
    {
        if (sessionStatus == SessionStatus.Frozen)
            return "offline";
        if (latestLifecycleEvent is null)
            return sessionStatus == SessionStatus.Failed ? "failed" : "idle";

        if (IsTerminalEvent(latestLifecycleEvent.Type))
            return "idle";
        if (sessionStatus == SessionStatus.Failed ||
            latestLifecycleEvent.Type == ConversationEventTypes.ErrorRecorded)
        {
            return "failed";
        }
        if (latestLifecycleEvent.Activity == RunActivity.Stale)
            return "idle";

        return "running";
    }

    private static bool IsTerminalEvent(string eventType)
        => eventType is
            ConversationEventTypes.TurnCompleted or
            ConversationEventTypes.TurnFailed or
            ConversationEventTypes.TurnCancelled or
            ConversationEventTypes.RunLeaseLost;

    private static DateTimeOffset ParseOccurredAt(string value)
        => DateTimeOffset.TryParse(value, out var parsed)
            ? parsed
            : DateTimeOffset.UtcNow;
}
