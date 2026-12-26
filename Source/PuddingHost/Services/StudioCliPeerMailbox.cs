using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PuddingAgentRuntimeBridge;
using PuddingChatScope;
using PuddingCliRuntime;
using PuddingCode.Diagnostics;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCode.Services;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingPlatform.Services.AgentChat;
using PuddingPlatform.Services.MessageGateway;
using PuddingPlatform.Services.Tasks;

namespace PuddingHost.Services;

internal sealed record StudioInboxItem(string MessageId, string Kind, string FromId, string From, string Text);

internal sealed class StudioCliPeerMailbox(BridgeTurn turn, StudioCliCatalog catalog, IServiceScopeFactory scopes,
    ExecutionLease lease, StudioHubBudgetOptions? budget = null) : ICliPeerMailbox
{
    // Reserved message_fabric_* facts are stripped from untrusted submissions. Never
    // take identities, a contact list or a fresh forwarding budget from the prompt.
    private const string ReplyPrefix = "cli-dm-reply-";
    private readonly int maxDelegatedHops = (budget ?? StudioHubBudgetOptions.Default).Normalized().HopBudget;
    private readonly Dictionary<string, string> sentOperationIds = new(StringComparer.Ordinal);
    private sealed record Delegation(string Sender, string[] Ancestors, HashSet<string> Contacts,
        long CommandRowId, string? ConversationId, bool Direct, bool External = false);
    private Delegation? delegation;
    // Non-null only on a verified continuation. Empty if the original text is no longer available.
    internal string? OriginalPeerRequest { get; private set; }
    internal bool CanCollaborate { get; private set; }
    internal int RemainingHops => delegation is null or { External: true } ? 0 : Math.Max(0, maxDelegatedHops - delegation.Ancestors.Length);

    private async Task<Delegation> ResolveDelegationAsync(PlatformDbContext db, BridgeOrigin.AgentDelegation origin,
        CancellationToken ct)
    {
        var s = turn.Session;
        var command = await db.ChatExecutionCommands.AsNoTracking().Where(c => c.CommandId == lease.CommandId &&
            c.TurnId == turn.TurnId && c.SessionId == s.SessionId && c.WorkspaceId == s.WorkspaceId &&
            c.AgentInstanceId == s.AgentId && c.UserId == s.ActorId).Select(c => new { c.Id, c.MetadataJson })
            .SingleOrDefaultAsync(ct) ?? throw new UnauthorizedAccessException();
        var facts = JsonSerializer.Deserialize<Dictionary<string, string>>(command.MetadataJson ?? "{}");
        // External delegations return exactly one terminal reply via the projection worker.
        // A peer cannot start a new chain with the owner's account or inherit sibling contacts.
        if (facts?.GetValueOrDefault(MessageFabricTurnMetadata.IsIngress) == "true" &&
            facts.GetValueOrDefault(MessageFabricTurnMetadata.FromKind) == MessageEndpointKinds.ExternalAgent &&
            facts.GetValueOrDefault(MessageFabricTurnMetadata.RoomId) == PuddingPlatform.Services.MessageFabric.LocalHubBackend.Room &&
            facts.GetValueOrDefault(MessageFabricTurnMetadata.MessageId) == origin.ParentOperationId &&
            facts.GetValueOrDefault(MessageFabricTurnMetadata.FromId) is { } external)
            return new(external, [], [], command.Id, null, false, true);
        if (facts == null || facts.GetValueOrDefault(MessageFabricTurnMetadata.IsIngress) != "true" ||
            facts.GetValueOrDefault(MessageFabricTurnMetadata.FromKind) != MessageEndpointKinds.Agent ||
            facts.GetValueOrDefault(MessageFabricTurnMetadata.FromId) is not { Length: > 0 } sender || sender == s.AgentId ||
            facts.GetValueOrDefault(MessageFabricTurnMetadata.CausationId) != origin.ParentOperationId)
            throw new UnauthorizedAccessException();

        var ancestors = JsonSerializer.Deserialize<string[]>(facts.GetValueOrDefault(MessageFabricTurnMetadata.CliAncestors) ?? "[]");
        var direct = facts.GetValueOrDefault(MessageFabricTurnMetadata.CliDirect) == "true";
        if (ancestors == null || ancestors.Length > maxDelegatedHops || ancestors.Length > 0 && !direct)
            throw new UnauthorizedAccessException();
        var contacts = new HashSet<string>(ancestors, StringComparer.Ordinal) { sender };
        // The original conversation controls inbox history even when workspace discovery is available.
        var conversation = facts.GetValueOrDefault(MessageFabricTurnMetadata.ConversationId);
        if (direct && MessageDeliveryPolicy.IsReplyFollowUp(facts))
        {
            var request = origin.ParentOperationId;
            if (facts.GetValueOrDefault(MessageFabricTurnMetadata.ReplyExpected) != "false" ||
                facts.GetValueOrDefault(MessageFabricTurnMetadata.ReplyToMessageId) != request ||
                facts.GetValueOrDefault(MessageFabricTurnMetadata.MessageId) != ReplyId(request))
                throw new UnauthorizedAccessException();
            // Fetch just the request this agent sent. Never load the peer's chat history.
            var content = await db.ChatMessages.AsNoTracking().Where(m => m.WorkspaceId == s.WorkspaceId &&
                m.SessionId == conversation && m.UserId == s.ActorId && m.MessageId == request)
                .Select(m => m.Content).SingleOrDefaultAsync(ct);
            var original = AgentContextEnvelopeRenderer.TryParse(content);
            OriginalPeerRequest = original is { MessageType: "agent_message" } && original.MessageId == request &&
                original.From.Id == s.AgentId && original.To.Any(p => p.Id == sender)
                    ? DiagnosticEvidenceRedactor.Sanitize("request", original.Context.Text) : "";
        }
        if (!direct && conversation != null)
        {
            var siblings = await (from m in db.RoomMessages
                join d in db.MessageDeliveries on m.MessageId equals d.MessageId
                where m.WorkspaceId == s.WorkspaceId && m.ConversationId == conversation &&
                    m.FromKind == MessageEndpointKinds.Agent && m.FromId == sender && m.CausationId == origin.ParentOperationId &&
                    d.WorkspaceId == s.WorkspaceId && d.TargetKind == MessageEndpointKinds.Agent &&
                    d.HandlingMode == MessageDeliveryHandlingModes.Execute && d.Status == MessageDeliveryStatuses.Delivered
                select d.TargetId).Distinct().ToListAsync(ct);
            contacts.UnionWith(siblings);
        }
        contacts.Remove(s.AgentId);
        return new(sender, ancestors, contacts, command.Id, conversation, direct);
    }

    // Called only after the Hub verified the live sender and recipient. Filter before LIMIT:
    // the same main session also holds private chats and other peers' turns.
    internal async Task<string?> ReadPreviousPeerReplyAsync(CancellationToken ct)
    {
        if (turn.Origin is not BridgeOrigin.AgentDelegation || delegation is not { } peer)
            throw new UnauthorizedAccessException();
        if (OriginalPeerRequest != null) return null;
        if (string.IsNullOrWhiteSpace(peer.ConversationId)) return null;
        var s = turn.Session;
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        var payload = await db.Database.SqlQuery<string>($"""
            SELECT e.payload AS Value FROM chat_execution_commands c
            JOIN conversation_events e ON e.conversation_id = c.session_id AND e.sequence = c.terminal_sequence
                AND e.workspace_id = c.workspace_id AND e.command_id = c.command_id AND e.turn_id = c.turn_id
            WHERE c.workspace_id = {s.WorkspaceId} AND c.session_id = {s.SessionId}
                AND c.user_id = {s.ActorId} AND c.agent_instance_id = {s.AgentId} AND c.Id < {peer.CommandRowId}
                AND c.status = 'succeeded' AND c.execution_provider_json IS NOT NULL AND e.type = 'turn.completed'
                AND CASE WHEN json_valid(c.metadata_json) THEN
                    json_extract(c.metadata_json, '$.message_fabric_ingress') = 'true'
                    AND coalesce(json_extract(c.metadata_json, '$.reply_follow_up'), 'false') <> 'true'
                    AND json_extract(c.metadata_json, '$.message_fabric_from_kind') = 'agent'
                    AND json_extract(c.metadata_json, '$.message_fabric_from_id') = {peer.Sender}
                    AND json_extract(c.metadata_json, '$.message_fabric_conversation_id') = {peer.ConversationId}
                    AND json_extract(c.metadata_json, '$.message_fabric_cli_direct') IS {(peer.Direct ? "true" : null)}
                    AND coalesce(json_extract(c.metadata_json, '$.message_fabric_cli_ancestors'), '[]') = {JsonSerializer.Serialize(peer.Ancestors)}
                END
            ORDER BY c.Id DESC LIMIT 1
            """).FirstOrDefaultAsync(ct);
        if (payload == null || ConversationTerminalMessageFormatter.Parse(payload) is not { IsError: false } reply)
            return null;
        var sanitized = DiagnosticEvidenceRedactor.Sanitize("reply", reply.Content);
        return sanitized == DiagnosticEvidenceRedactor.RedactedValue ? null : sanitized;
    }

    public Task<CliPeerContext> ReadAsync(CancellationToken ct) => ReadAsync(false, ct);

    internal Task<CliPeerContext> ReadMainContactsAsync(CancellationToken ct) =>
        new StudioCliPeerMailbox(turn, catalog, scopes, lease, budget).ReadAsync(true, ct, includeReplies: false);

    internal async Task<CliPeerContext> ReadAsync(bool requireSource, CancellationToken ct, bool includeReplies = true,
        bool requireManageAgents = false)
    {
        CanCollaborate = false;
        var session = turn.Session;
        if (session.ActorId is not { } actor)
            return new([], []);
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var sessions = services.GetRequiredService<AgentMainSessionResolver>();
        if (requireSource)
        {
            var binding = catalog.Resolve(session.WorkspaceId, session.AgentId, actor, out var manifest);
            if (binding != new RuntimeBridgeProviderBinding(session.ProviderId, session.BindingRevision) ||
                (requireManageAgents && (turn.Origin is not BridgeOrigin.UserChat ||
                    !StudioCliCatalog.CanManageAgents(manifest))))
                throw new UnauthorizedAccessException();
        }
        if (await catalog.ContactAsync(session.WorkspaceId, actor, session.AgentId, sessions, ct) == null)
        {
            if (requireSource) throw new UnauthorizedAccessException();
            return new([], []);
        }
        if (turn.Origin is BridgeOrigin.TaskDiscussion or BridgeOrigin.TaskAssignment)
        {
            // Check the live account, but never enumerate contacts or fetch private replies.
            var db = services.GetRequiredService<PlatformDbContext>();
            if (!requireSource || await WorkspaceAccessQuery.FindUserTypeAsync(db,
                session.WorkspaceId, actor, WorkspaceAccessPolicy.Write, ct) == null)
                throw new UnauthorizedAccessException();
            // Revalidate on mount and on every tool call. Even a reassignment to this
            // same agent must not let an older turn operate on the new attempt.
            if (turn.Origin is BridgeOrigin.TaskAssignment assignment &&
                (turn.TaskId == null ||
                 !await IsValidAssignmentCallerAsync(services, db, session, actor, turn.TaskId, ct) ||
                 await services.GetRequiredService<TaskAgentCommandService>().FindPeerAssignmentAsync(
                     session.WorkspaceId, session.AgentId, turn.TaskId, lease.ConversationId, lease.RunId, ct)
                     != assignment.AssignmentId))
                throw new UnauthorizedAccessException("当前任务指派已失效。");
            return new([], []);
        }
        var peers = new List<CliPeer>();
        if (turn.Origin is BridgeOrigin.AgentDelegation origin)
        {
            var main = await sessions.ResolveAsync(session.WorkspaceId, actor, session.AgentId, ct);
            if (!requireSource || main is not { SessionRole: SessionRole.Main } || main.SessionId != session.SessionId ||
                (main.PrincipalId ?? main.AgentInstanceId) != session.AgentId)
                throw new UnauthorizedAccessException();
            delegation ??= await ResolveDelegationAsync(services.GetRequiredService<PlatformDbContext>(), origin, ct);
            if (delegation.External)
            {
                var binding = services.GetRequiredService<PuddingMcpHub.ExternalAgentBindingStore>()
                    .Find(session.WorkspaceId, delegation.Sender);
                if (binding is not { Enabled: true, TokenActive: true } || binding.ActorId != actor ||
                    !binding.AllowedHubPermissions.Contains(PuddingMcpServer.Contracts.McpPermissionGroups.PeerMessaging))
                    throw new UnauthorizedAccessException();
                return new([new(binding.AgentId, binding.DisplayName, "mcp")], []);
            }
        }
        // Only internal, unbound turns may expand beyond the original conversation. Re-read both
        // the resident manifest and the account's workspace access on every Hub call.
        CanCollaborate = requireSource && turn.TaskId == null &&
            (turn.Origin is BridgeOrigin.UserChat || delegation is { External: false }) &&
            await services.GetRequiredService<IAgentManagementGrantChecker>()
                .CanUseTaskBoardAsync(session.WorkspaceId, session.AgentId, actor, ct);
        if (delegation != null && !CanCollaborate)
        {
            foreach (var id in delegation.Contacts)
                if (await catalog.ContactAsync(session.WorkspaceId, actor, id, sessions, ct) is { } peer)
                    peers.Add(peer);
        }
        else
        {
            foreach (var a in await services.GetRequiredService<IWorkspaceAgentCatalog>().ListAgentsAsync(session.WorkspaceId, ct))
                if (a is { IsEnabled: true, IsFrozen: false, Lifecycle: "Resident", ReclaimedAtUtc: null, BoundTaskId: null } &&
                    a.AgentId != session.AgentId &&
                    await catalog.ContactAsync(session.WorkspaceId, actor, a.AgentId, sessions, ct) is { } contact)
                    peers.Add(contact);
        }
        if (delegation != null)
        {
            if (!peers.Any(p => p.Id == delegation.Sender)) throw new UnauthorizedAccessException();
            return new(peers, []);
        }
        if (!includeReplies || peers.Count == 0) return new(peers, []);
        var items = await InboxAsync(peers, 6, ct, repliesOnly: true);
        var replies = items.Select(e => new CliPeerReply(e.From, e.Text)).ToArray();
        return new(peers, replies);
    }

    private static async Task<bool> IsValidAssignmentCallerAsync(
        IServiceProvider services, PlatformDbContext db, BridgeSession session, string actor, string taskId, CancellationToken ct)
    {
        var caller = await services.GetRequiredService<ITaskCrewAgentService>()
            .ReadCallerAsync(session.WorkspaceId, session.AgentId, ct);
        if (caller is not { IsEnabled: true, IsFrozen: false, ReclaimedAtUtc: null })
            return false;
        if (session.AgentId.StartsWith("crew.", StringComparison.Ordinal))
        {
            if (caller is not { Lifecycle: "TaskBound", BoundTaskId: { Length: > 0 } bound, Crew.OwnerId: { } owner } ||
                owner != actor ||
                session.SessionId != new ScopedSessionKey(
                    session.WorkspaceId, owner, SessionScope.TaskBound, session.AgentId, bound).TaskSessionId())
                return false;
            return await db.WorkspaceTasks.AsNoTracking().AnyAsync(t =>
                t.WorkspaceId == session.WorkspaceId && t.TaskId == taskId &&
                (t.TaskId == bound || t.ParentTaskId == bound), ct);
        }
        return caller is { Lifecycle: null or "Resident", BoundTaskId: null };
    }

    internal async Task<IReadOnlyList<StudioInboxItem>> InboxAsync(IReadOnlyList<CliPeer> peers, int limit,
        CancellationToken ct, bool repliesOnly = false)
    {
        var s = turn.Session;
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        var query = db.ChatMessages.AsNoTracking().Where(m => m.WorkspaceId == s.WorkspaceId && m.SessionId == s.SessionId &&
            m.UserId == s.ActorId && m.MessageId.StartsWith("cli-dm-"));
        HashSet<string>? allowedReplyIds = null;
        if (turn.Origin is BridgeOrigin.AgentDelegation)
        {
            var sentIds = await db.ConversationEvents.AsNoTracking()
                .Where(e => e.WorkspaceId == s.WorkspaceId && e.ConversationId == s.SessionId &&
                    e.TurnId == turn.TurnId && e.Type == "cli.peer.sending" && e.CorrelationId != null)
                .Select(e => e.CorrelationId!)
                .ToListAsync(ct);
            allowedReplyIds = new HashSet<string>(sentIds.Select(ReplyId), StringComparer.Ordinal)
            {
                ReplyId(MessageId(turn.TurnId))
            };
            var replyIds = allowedReplyIds.ToArray();
            // Direct messages are keyed by the sender's turn. Only replies are scoped to our own turn.
            query = query.Where(m => replyIds.Contains(m.MessageId) || (!repliesOnly && !m.MessageId.StartsWith(ReplyPrefix)));
        }
        else if (repliesOnly) query = query.Where(m => m.MessageId.StartsWith(ReplyPrefix));
        var items = new List<StudioInboxItem>();
        await foreach (var row in query.OrderByDescending(m => m.Id).Select(m => new { m.MessageId, m.Content })
            .AsAsyncEnumerable().WithCancellation(ct))
        {
            var e = AgentContextEnvelopeRenderer.TryParse(row.Content);
            if (e?.MessageType is not ("agent_message" or "agent_reply") || e.MessageId != row.MessageId ||
                !e.To.Any(p => p.Id == s.AgentId) || !peers.Any(p => p.Id == e.From.Id)) continue;
            if (allowedReplyIds != null && e.MessageType != (allowedReplyIds.Contains(e.MessageId) ? "agent_reply" : "agent_message")) continue;
            if (delegation != null && e.MessageType == "agent_message" && !delegation.Contacts.Contains(e.From.Id)) continue;
            items.Add(new(e.MessageId, e.MessageType, e.From.Id, e.From.DisplayName ?? e.From.Id,
                e.Context.Text[..Math.Min(4000, e.Context.Text.Length)]));
            if (items.Count == limit) break;
        }
        items.Reverse();
        return items;
    }

    public Task SendAsync(string peerId, string text, CancellationToken ct) =>
        SendAsync(peerId, text, null, ct);

    internal bool CanSteer(string peerId) =>
        turn.Origin is BridgeOrigin.UserChat ||
        turn.Origin is BridgeOrigin.AgentDelegation && delegation is { External: false } && RemainingHops > 0 &&
            (OriginalPeerRequest == null || peerId != delegation.Sender) &&
            (CanCollaborate || delegation.Contacts.Contains(peerId));

    internal async Task<string> SendAsync(string peerId, string text, string? operationId, CancellationToken ct)
    {
        var s = turn.Session;
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var sessions = services.GetRequiredService<AgentMainSessionResolver>();
        if (s.AgentId.StartsWith("crew.", StringComparison.Ordinal) && peerId.StartsWith("crew.", StringComparison.Ordinal))
            throw new UnauthorizedAccessException("请通过任务验收包交接。");
        if (!CanSteer(peerId) || s.ActorId is not { } actor || peerId == s.AgentId ||
            await catalog.ContactAsync(s.WorkspaceId, actor, s.AgentId, sessions, ct) is not { } from ||
            await catalog.ContactAsync(s.WorkspaceId, actor, peerId, sessions, ct) is not { } to)
            throw new UnauthorizedAccessException();
        var destination = await MainSessionAsync(services, s.WorkspaceId, actor, peerId, ct, to.Driver != "api");
        string id;
        if (string.IsNullOrEmpty(operationId)) id = MessageId(turn.TurnId);
        else if (!sentOperationIds.TryGetValue(operationId, out id!))
            id = sentOperationIds.Count == 0 ? MessageId(turn.TurnId) : MessageId(turn.TurnId, operationId);
        var fingerprint = ExternalToolRuntimeBridge.Key(JsonSerializer.Serialize(new[] { peerId, text }));
        var prior = await services.GetRequiredService<PlatformDbContext>().ConversationEvents.AsNoTracking()
            .Where(e => e.ConversationId == s.SessionId && e.EventId == id + "-send").Select(e => e.Payload).SingleOrDefaultAsync(ct);
        if (prior != null && JsonSerializer.Deserialize<JsonElement>(prior).GetProperty("fingerprint").GetString() != fingerprint)
            throw new PuddingAgentHub.Contracts.HubException(PuddingAgentHub.Contracts.HubError.OperationConflict);
        await services.GetRequiredService<IExecutionJournal>().AppendOutputAsync(lease, [
            new NewConversationEvent(prior == null ? id + "-send" : Guid.NewGuid().ToString("N"),
                prior == null ? "cli.peer.sending" : "cli.peer.retry", 1, s.WorkspaceId, turn.TurnId,
                lease.CommandId, lease.RunId, null, id, null, null, JsonSerializer.SerializeToElement(new { recipient = peerId, fingerprint }),
                AgentId: s.AgentId, ProducerComponent: "studio.cli")], ct);
        var envelope = Envelope(s.WorkspaceId, destination, id, from, to, text, false);
        await SubmitDirectAsync(services, actor, envelope, s.SessionId, turn.OperationId,
            delegation == null ? null : JsonSerializer.Serialize(delegation.Ancestors.Append(delegation.Sender)), ct);
        if (!string.IsNullOrEmpty(operationId)) sentOperationIds[operationId] = id;
        return id;
    }

    internal static async Task SubmitDirectAsync(IServiceProvider services, string actor, AgentContextEnvelope envelope,
        string sourceSession, string causationId, string? ancestors, CancellationToken ct)
    {
        var metadata = AgentContextEnvelopeRenderer.FlattenMetadata(envelope);
        metadata[MessageFabricTurnMetadata.IsIngress] = "true";
        metadata[MessageFabricTurnMetadata.CliDirect] = "true";
        // The direct envelope addresses the recipient session. Pin the source session separately for continuity.
        metadata[MessageFabricTurnMetadata.ConversationId] = sourceSession;
        metadata[MessageFabricTurnMetadata.ReplyExpected] = envelope.ReplyToMessageId == null ? "true" : "false";
        metadata[MessageFabricTurnMetadata.MessageId] = envelope.MessageId;
        metadata[MessageFabricTurnMetadata.FromKind] = MessageEndpointKinds.Agent;
        metadata[MessageFabricTurnMetadata.FromId] = envelope.From.Id;
        metadata[MessageFabricTurnMetadata.CausationId] = causationId;
        if (ancestors != null) metadata[MessageFabricTurnMetadata.CliAncestors] = ancestors;
        if (envelope.ReplyToMessageId is { } requestId)
        {
            metadata["source"] = "conversation_reply_projection";
            metadata[MessageDeliveryPolicy.IntentMetadataKey] = MessageIntents.AgentReply;
            metadata[MessageDeliveryPolicy.ReplyFollowUpMetadataKey] = "true";
            metadata["reply_to_message_id"] = requestId;
            metadata[MessageFabricTurnMetadata.ReplyToMessageId] = requestId;
            metadata[MessageFabricTurnMetadata.CorrelationId] = requestId;
        }
        await services.GetRequiredService<ISubmitTurnHandler>().HandleAsync(new SubmitTurnCommand(
            envelope.ConversationId!, envelope.WorkspaceId, actor, envelope.MessageId, envelope.MessageId,
            new RecipientRequest { Type = "agent", AgentIds = [envelope.To.Single().Id] },
            [new ContentPart { Type = "text", Text = AgentContextEnvelopeRenderer.RenderForAgent(envelope) }], metadata)
            { IsTrustedMessageFabricIngress = true }, ct);
    }

    internal static string MessageId(string turnId) => "cli-dm-" + ExternalToolRuntimeBridge.Key(turnId)[..40];
    internal static string MessageId(string turnId, string operationId) =>
        "cli-dm-" + ExternalToolRuntimeBridge.Key(turnId + "\0" + operationId)[..40];
    internal static string ReplyId(string requestId) => ReplyPrefix + ExternalToolRuntimeBridge.Key(requestId)[..40];

    internal static async Task<string> MainSessionAsync(IServiceProvider sp, string workspace, string actor,
        string agent, CancellationToken ct, bool create = true)
    {
        var resolver = sp.GetRequiredService<AgentMainSessionResolver>();
        var session = await resolver.ResolveAsync(workspace, actor, agent, ct);
        if (session == null && create)
        {
            var row = await sp.GetRequiredService<WorkspaceAgentFileService>().GetAgentAsync(workspace, agent, ct)
                ?? throw new UnauthorizedAccessException();
            await sp.GetRequiredService<ISessionRepository>().EnsureMainAsync(workspace, "agent", agent,
                row.SourceTemplateId ?? "", actor, row.Name, ct);
            session = await resolver.ResolveAsync(workspace, actor, agent, ct);
        }
        if (session == null || (session.PrincipalId ?? session.AgentInstanceId) != agent)
            throw new UnauthorizedAccessException();
        return session.SessionId;
    }

    internal static AgentContextEnvelope Envelope(string workspace, string session, string id, CliPeer from,
        CliPeer to, string text, bool reply) => new()
    {
        WorkspaceId = workspace, ConversationId = session, MessageId = id, CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        MessageType = reply ? "agent_reply" : "agent_message", ContentType = "text",
        From = new("agent", from.Id, from.Name), To = [new("agent", to.Id, to.Name)], Constraints = [],
        Context = new("text", text)
    };
}

internal sealed class StudioCliPeerReplyDelivery(StudioCliCatalog catalog, IServiceProvider services,
    IConversationNotificationStore notifications) : ICliPeerReplyDelivery
{
    public async Task DeliverAsync(string workspace, string actor, string sender, string recipient,
        string requestId, string text, CancellationToken ct, CliPeerReplyContinuation? continuation = null)
    {
        var sessions = services.GetRequiredService<AgentMainSessionResolver>();
        if (sender == recipient || await catalog.ContactAsync(workspace, actor, sender, sessions, ct) is not { } from ||
            await catalog.ContactAsync(workspace, actor, recipient, sessions, ct) is not { } to)
            throw new MessageTargetUnavailableException(recipient);
        string destination;
        try { destination = await StudioCliPeerMailbox.MainSessionAsync(services, workspace, actor, recipient, ct,
            continuation == null && to.Driver != "api"); }
        catch (UnauthorizedAccessException) { throw new MessageTargetUnavailableException(recipient); }
        var id = StudioCliPeerMailbox.ReplyId(requestId);
        var envelope = StudioCliPeerMailbox.Envelope(workspace, destination, id, from, to, text, true)
            with { ReplyToMessageId = requestId, CorrelationId = requestId };
        if (continuation != null)
        {
            var db = services.GetRequiredService<PlatformDbContext>();
            if (destination != continuation.RequesterSessionId || to.Driver == "api")
                throw new MessageTargetUnavailableException(recipient);
            var sent = await (from e in db.ConversationEvents
                join c in db.ChatExecutionCommands on e.CommandId equals c.CommandId
                where e.WorkspaceId == workspace && e.ConversationId == destination && e.AgentId == recipient &&
                    e.EventId == requestId + "-send" && e.Type == "cli.peer.sending" && e.CorrelationId == requestId &&
                    c.WorkspaceId == workspace && c.SessionId == destination && c.AgentInstanceId == recipient &&
                    c.UserId == actor && c.TurnId == e.TurnId
                select e.Payload).SingleOrDefaultAsync(ct);
            if (sent == null || !JsonSerializer.Deserialize<JsonElement>(sent).TryGetProperty("recipient", out var target)
                || target.GetString() != sender)
                throw new MessageTargetUnavailableException(recipient);
            // Existing passive notifications from a previous build must never become new work.
            if (await db.ChatMessages.AsNoTracking().AnyAsync(m => m.WorkspaceId == workspace &&
                m.SessionId == destination && m.MessageId == id, ct)) return;

            await StudioCliPeerMailbox.SubmitDirectAsync(services, actor, envelope, continuation.PeerSessionId,
                requestId, continuation.Ancestors, ct);
            return;
        }
        await notifications.AcceptAsync(new(workspace, destination, recipient, id,
            AgentContextEnvelopeRenderer.RenderForAgent(envelope), envelope.CreatedAt, actor,
            AgentContextEnvelopeRenderer.FlattenMetadata(envelope), requestId, requestId), ct);
    }
}
