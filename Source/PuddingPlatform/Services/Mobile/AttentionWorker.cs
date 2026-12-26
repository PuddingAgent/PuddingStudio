using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Abstractions;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingPlatform.Data;

namespace PuddingPlatform.Services.Mobile;

/// <summary>Reconcile durable pending items even after a restart or an offline WebSocket.</summary>
public sealed class AttentionWorker(IServiceScopeFactory scopes, MobileConnections connections,
    UserPresenceTracker presence, ILogger<AttentionWorker> logger) : BackgroundService
{
    private sealed record AttentionNotice(string Id, string Kind, string Workspace, string User, string? Agent, string? Session,
        string? TaskId = null);
    private sealed record PendingAttentionNotice(DateTimeOffset FirstSeen, bool Sent);
    private readonly Dictionary<AttentionNotice, PendingAttentionNotice> _pending = [];
    private int _tick;
    private readonly Dictionary<string, (long Chat, long Task)> _cursors = new(StringComparer.Ordinal);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try { await ReconcileAsync(DateTimeOffset.UtcNow, stoppingToken); }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Unable to refresh mobile attention inbox");
            }
        }
    }

    internal async Task ReconcileAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<PlatformDbContext>();
        var users = await db.Database.SqlQuery<string>($"SELECT DISTINCT user_id AS Value FROM mobile_devices WHERE status='active'")
            .ToListAsync(ct);
        presence.Prune(now.AddHours(-1));
        foreach (var stale in _pending.Keys.Where(k => !users.Contains(k.User)).ToArray()) _pending.Remove(stale);
        foreach (var stale in _cursors.Keys.Where(u => !users.Contains(u) || !connections.Connected(u)).ToArray())
            _cursors.Remove(stale);
        if (users.Count == 0) return;
        var policy = await MobilePolicy.ReadAsync(db, ct);
        if (!policy.Enabled) return;
        var tasks = _tick++ % 5 == 0;
        foreach (var user in users)
        {
            try
            {
                var online = connections.Connected(user);
                if (online) await ForwardUpdatesAsync(db, user, ct);
                var snapshot = await services.GetRequiredService<AttentionInbox>().ReadAsync(user, null, tasks && online, ct);
                var prefs = await AttentionPreferences.ReadAsync(db, user, ct);
                var current = new HashSet<AttentionNotice>();
                void Track(JsonObject item, string id, string kind) =>
                    current.Add(new(item[id]!.ToString(), kind, item["workspaceId"]!.ToString(), user,
                        item["agentId"]?.ToString(), item["sessionId"]?.ToString(), item["taskId"]?.ToString()));
                foreach (var a in snapshot.Approvals) Track(a, "approvalId", "approval.requested");
                foreach (var q in snapshot.Questions) Track(q, "questionId", "question.created");
                foreach (var t in snapshot.TaskConfirmations) Track(t, "confirmationId", "task.confirmation_requested");
                foreach (var t in snapshot.BlockedAlerts) Track(t, "alertId", "task.updated");
                foreach (var h in snapshot.ApprovalHotspots)
                    current.Add(new(h.HotspotId, "approval.hotspot_detected", h.WorkspaceId, user, null, null));

                foreach (var prior in _pending.Keys.Where(k => k.User == user && !current.Contains(k) &&
                    (tasks || !k.Kind.StartsWith("task.", StringComparison.Ordinal))).ToArray())
                {
                    _pending.Remove(prior);
                    if (prior.Kind == "approval.requested") Send(prior, "approval.resolved");
                    if (prior.Kind == "question.created") Send(prior, "question.answered");
                    Send(prior, "attention.resolved");
                }

                foreach (var item in current)
                {
                    if (_pending.TryAdd(item, new(now, false))) Send(item, item.Kind);
                    var pending = _pending[item];
                    if (pending.Sent || item.Kind is not ("approval.requested" or "question.created") ||
                        (now - pending.FirstSeen).TotalSeconds <= policy.OfflineFallbackSeconds ||
                        connections.Connected(user) || !presence.ShouldEscalate(user, item.Workspace, now,
                            policy.OfflineFallbackSeconds, prefs.DesktopEscalationSeconds)) continue;
                    if (await FallbackAsync(services, item, ct)) _pending[item] = pending with { Sent = true };
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Mobile attention reconciliation failed for one account");
            }
        }
    }

    // Read forward from a per-account high-water mark. Reconnect history is fetched through
    // the session replay endpoint. Never broadcast another user's conversation to a workspace.
    private async Task ForwardUpdatesAsync(PlatformDbContext db, string user, CancellationToken ct)
    {
        var head = await db.ConversationEvents.MaxAsync(e => (long?)e.Id, ct) ?? 0;
        var taskHead = await db.TaskEvents.MaxAsync(e => (long?)e.Id, ct) ?? 0;
        if (!_cursors.TryGetValue(user, out var cursor))
        {
            if (connections.StartFor(user) is not { } start) return;
            _cursors[user] = cursor = start;
        }
        if (cursor == (head, taskHead)) return;
        var spaces = WorkspaceAccessQuery.FilterAccessibleWorkspaces(db, user).Select(w => w.WorkspaceId);
        var chat = await (from e in db.ConversationEvents.AsNoTracking()
            join c in db.ChatExecutionCommands on e.CommandId equals c.CommandId
            where e.Id > cursor.Chat && e.Id <= head && c.UserId == user && c.SessionId == e.ConversationId &&
                c.WorkspaceId == e.WorkspaceId && spaces.Contains(e.WorkspaceId) &&
                (e.Type == ConversationEventTypes.MessageContentAppended || e.Type == ConversationEventTypes.TurnCompleted ||
                 e.Type == ConversationEventTypes.TurnFailed || e.Type == ConversationEventTypes.TurnCancelled ||
                 e.Type == ConversationEventTypes.TurnStarted)
            orderby e.Id
            select new { e.Id, e.Type, e.WorkspaceId, c.SessionId, c.AgentInstanceId, e.Sequence, e.TurnId, e.MessageId, e.Payload })
            .Take(48).ToListAsync(ct);
        foreach (var e in chat)
        {
            if (PuddingChatScope.ScopedSessionKey.IsTaskSession(e.SessionId)) continue;
            var type = e.Type switch
            {
                ConversationEventTypes.MessageContentAppended => "chat.turn_delta",
                ConversationEventTypes.TurnStarted => "chat.agent_status_changed",
                _ => "chat.turn_completed"
            };
            var content = JsonNode.Parse(e.Payload) as JsonObject;
            connections.Publish(user, e.WorkspaceId, type, new
            {
                e.SessionId, agentId = e.AgentInstanceId, e.Sequence, e.TurnId, e.MessageId,
                delta = (content?["delta"] ?? content?["text"] ?? content?["content"])?.ToString(),
                status = e.Type
            });
        }
        var changes = await db.TaskEvents.Where(t => t.Id > cursor.Task && t.Id <= taskHead && spaces.Contains(t.WorkspaceId))
            .OrderBy(t => t.Id).Select(t => new { t.Id, t.WorkspaceId, t.TaskId }).Take(48).ToListAsync(ct);
        foreach (var e in changes.DistinctBy(t => (t.WorkspaceId, t.TaskId)))
            connections.Publish(user, e.WorkspaceId, "task.updated", new { e.TaskId });
        _cursors[user] = (chat.Count == 48 ? chat[^1].Id : head, changes.Count == 48 ? changes[^1].Id : taskHead);
    }

    private void Send(AttentionNotice item, string type)
    {
        var field = item.Kind switch
        {
            "approval.requested" => "approvalId",
            "question.created" => "questionId",
            "approval.hotspot_detected" => "hotspotId",
            "task.confirmation_requested" => "confirmationId",
            _ => "alertId"
        };
        connections.Publish(item.User, item.Workspace, type, new JsonObject
        {
            ["attentionId"] = item.Id, [field] = item.Id, ["taskId"] = item.TaskId,
            ["sessionId"] = item.Session, ["agentId"] = item.Agent
        });
    }

    private static async Task<bool> FallbackAsync(IServiceProvider services, AttentionNotice item, CancellationToken ct)
    {
        if (item.Agent == null || item.Session == null) return false;
        var recipients = await services.GetRequiredService<IFeishuRecipientDirectory>().ListAsync(item.Workspace, item.Agent, ct);
        // Same unambiguous, channel-bound privileged recipient rule as send_message.
        if (recipients.Count != 1) return false;
        var recipient = recipients[0];
        var id = DeviceProof.Hash($"attention:{item.User}:{item.Workspace}:{item.Kind}:{item.Id}")[..32];
        await services.GetRequiredService<IMessageSystem>().SendAsync(new MessageEnvelope
        {
            MessageId = id,
            From = new MessageAddress { Kind = MessageEndpointKinds.Agent, Id = item.Agent, WorkspaceId = item.Workspace },
            To = [new MessageAddress { Kind = MessageEndpointKinds.Connector, Id = recipient.ConnectorId, WorkspaceId = item.Workspace }],
            ConversationId = item.Session, RoomId = item.Session, CorrelationId = item.Session,
            Audience = MessageAudiences.Direct, Visibility = MessageVisibilities.Private,
            ContentType = MessageContentTypes.Text, Content = "PuddingStudio 有一项待处理请求，请打开收件箱查看。",
            Metadata = new Dictionary<string, string>
            {
                [MessageGatewayMetadata.ChannelId] = recipient.ChannelId,
                [MessageGatewayMetadata.ChannelType] = "feishu",
                [MessageGatewayMetadata.ConnectorId] = recipient.ConnectorId,
                [MessageGatewayMetadata.ReceiveId] = recipient.OpenId,
                [MessageGatewayMetadata.ReceiveIdType] = "open_id",
                [MessageGatewayMetadata.IdempotencyKey] = id,
                [MessageGatewayMetadata.IsProjection] = "true"
            }
        }, ct);
        return true;
    }
}
