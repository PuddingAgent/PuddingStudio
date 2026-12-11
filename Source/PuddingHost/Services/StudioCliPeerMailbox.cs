using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PuddingAgentRuntimeBridge;
using PuddingCliRuntime;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCode.Services;
using PuddingPlatform.Data;
using PuddingPlatform.Services;
using PuddingPlatform.Services.AgentChat;

namespace PuddingHost.Services;

internal sealed record StudioInboxItem(string MessageId, string Kind, string FromId, string From, string Text);

internal sealed class StudioCliPeerMailbox(BridgeTurn turn, StudioCliCatalog catalog, IServiceScopeFactory scopes,
    ExecutionLease lease) : ICliPeerMailbox
{
    public Task<CliPeerContext> ReadAsync(CancellationToken ct) => ReadAsync(false, ct);

    internal async Task<CliPeerContext> ReadAsync(bool requireSource, CancellationToken ct, bool includeReplies = true)
    {
        var session = turn.Session;
        if (session.ActorId is not { } actor)
            return new([], []);
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var sessions = services.GetRequiredService<AgentMainSessionResolver>();
        if (requireSource && catalog.Resolve(session.WorkspaceId, session.AgentId, actor) !=
            new RuntimeBridgeProviderBinding(session.ProviderId, session.BindingRevision))
            throw new UnauthorizedAccessException();
        if (await catalog.ContactAsync(session.WorkspaceId, actor, session.AgentId, sessions, ct) == null)
        {
            if (requireSource) throw new UnauthorizedAccessException();
            return new([], []);
        }
        var peers = new List<CliPeer>();
        foreach (var a in await services.GetRequiredService<IWorkspaceAgentCatalog>().ListAgentsAsync(session.WorkspaceId, ct))
            if (a.IsEnabled && !a.IsFrozen && a.AgentId != session.AgentId &&
                await catalog.ContactAsync(session.WorkspaceId, actor, a.AgentId, sessions, ct) is { } contact)
                peers.Add(contact);
        if (!includeReplies || peers.Count == 0) return new(peers, []);
        var items = await InboxAsync(peers, 6, ct, repliesOnly: true);
        var replies = items.Select(e => new CliPeerReply(e.From, e.Text)).ToArray();
        return new(peers, replies);
    }

    internal async Task<IReadOnlyList<StudioInboxItem>> InboxAsync(IReadOnlyList<CliPeer> peers, int limit,
        CancellationToken ct, bool repliesOnly = false)
    {
        var s = turn.Session;
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        var query = db.ChatMessages.AsNoTracking().Where(m => m.WorkspaceId == s.WorkspaceId && m.SessionId == s.SessionId &&
            m.UserId == s.ActorId && m.MessageId.StartsWith("cli-dm-"));
        if (repliesOnly) query = query.Where(m => m.MessageId.StartsWith("cli-dm-reply-"));
        var items = new List<StudioInboxItem>();
        await foreach (var row in query.OrderByDescending(m => m.Id).Select(m => new { m.MessageId, m.Content })
            .AsAsyncEnumerable().WithCancellation(ct))
        {
            var e = AgentContextEnvelopeRenderer.TryParse(row.Content);
            if (e?.MessageType is not ("agent_message" or "agent_reply") || e.MessageId != row.MessageId ||
                !e.To.Any(p => p.Id == s.AgentId) || !peers.Any(p => p.Id == e.From.Id)) continue;
            items.Add(new(e.MessageId, e.MessageType, e.From.Id, e.From.DisplayName ?? e.From.Id,
                e.Context.Text[..Math.Min(4000, e.Context.Text.Length)]));
            if (items.Count == limit) break;
        }
        items.Reverse();
        return items;
    }

    public async Task SendAsync(string peerId, string text, CancellationToken ct)
    {
        var s = turn.Session;
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var sessions = services.GetRequiredService<AgentMainSessionResolver>();
        if (turn.Origin is not BridgeOrigin.UserChat || s.ActorId is not { } actor || peerId == s.AgentId ||
            await catalog.ContactAsync(s.WorkspaceId, actor, s.AgentId, sessions, ct) is not { } from ||
            await catalog.ContactAsync(s.WorkspaceId, actor, peerId, sessions, ct) is not { } to)
            throw new UnauthorizedAccessException();
        var destination = await MainSessionAsync(services, s.WorkspaceId, actor, peerId, ct, to.Driver != "api");
        var id = MessageId(turn.TurnId);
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
        var metadata = AgentContextEnvelopeRenderer.FlattenMetadata(envelope);
        metadata[MessageFabricTurnMetadata.IsIngress] = "true";
        metadata[MessageFabricTurnMetadata.CliDirect] = "true";
        metadata[MessageFabricTurnMetadata.ReplyExpected] = "true";
        metadata[MessageFabricTurnMetadata.MessageId] = id;
        metadata[MessageFabricTurnMetadata.FromKind] = MessageEndpointKinds.Agent;
        metadata[MessageFabricTurnMetadata.FromId] = from.Id;
        metadata[MessageFabricTurnMetadata.CausationId] = turn.OperationId;
        await services.GetRequiredService<ISubmitTurnHandler>().HandleAsync(new SubmitTurnCommand(
            destination, s.WorkspaceId, actor, id, id, new RecipientRequest { Type = "agent", AgentIds = [peerId] },
            [new ContentPart { Type = "text", Text = AgentContextEnvelopeRenderer.RenderForAgent(envelope) }], metadata)
            { IsTrustedMessageFabricIngress = true }, ct);
    }

    internal static string MessageId(string turnId) => "cli-dm-" + ExternalToolRuntimeBridge.Key(turnId)[..40];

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
        string requestId, string text, CancellationToken ct)
    {
        var sessions = services.GetRequiredService<AgentMainSessionResolver>();
        if (sender == recipient || await catalog.ContactAsync(workspace, actor, sender, sessions, ct) is not { } from ||
            await catalog.ContactAsync(workspace, actor, recipient, sessions, ct) is not { } to)
            throw new MessageTargetUnavailableException(recipient);
        string destination;
        try { destination = await StudioCliPeerMailbox.MainSessionAsync(services, workspace, actor, recipient, ct, to.Driver != "api"); }
        catch (UnauthorizedAccessException) { throw new MessageTargetUnavailableException(recipient); }
        var id = "cli-dm-reply-" + ExternalToolRuntimeBridge.Key(requestId)[..40];
        var envelope = StudioCliPeerMailbox.Envelope(workspace, destination, id, from, to, text, true)
            with { ReplyToMessageId = requestId, CorrelationId = requestId };
        await notifications.AcceptAsync(new(workspace, destination, recipient, id,
            AgentContextEnvelopeRenderer.RenderForAgent(envelope), envelope.CreatedAt, actor,
            AgentContextEnvelopeRenderer.FlattenMetadata(envelope), requestId, requestId), ct);
    }
}
