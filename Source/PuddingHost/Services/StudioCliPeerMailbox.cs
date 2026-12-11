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

internal sealed class StudioCliPeerMailbox(BridgeTurn turn, StudioCliCatalog catalog, IServiceScopeFactory scopes,
    ExecutionLease lease) : ICliPeerMailbox
{
    public async Task<CliPeerContext> ReadAsync(CancellationToken ct)
    {
        var session = turn.Session;
        if (session.ActorId is not { } actor || catalog.Contact(session.WorkspaceId, actor, session.AgentId) == null)
            return new([], []);
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var agents = await services.GetRequiredService<IWorkspaceAgentCatalog>().ListAgentsAsync(session.WorkspaceId, ct);
        var installs = catalog.List(session.WorkspaceId, actor);
        var ids = installs.Select(i => i.InstallationId).ToHashSet(StringComparer.Ordinal);
        var direct = installs.Where(i => i.AgentId != null).Select(i => i.AgentId!).ToHashSet(StringComparer.Ordinal);
        var peers = agents.Where(a => a.IsEnabled && !a.IsFrozen && a.AgentId != session.AgentId &&
                (a.CliInstallationId is { } id && ids.Contains(id) || direct.Contains(a.AgentId)))
            .Select(a => catalog.Contact(session.WorkspaceId, actor, a.AgentId)).OfType<CliPeer>().ToArray();
        if (peers.Length == 0) return new([], []);
        var db = services.GetRequiredService<PlatformDbContext>();
        var history = await db.ChatMessages.AsNoTracking().Where(m => m.WorkspaceId == session.WorkspaceId &&
                m.SessionId == session.SessionId && m.AgentInstanceId == session.AgentId &&
                m.UserId == actor && m.MessageId.StartsWith("cli-dm-reply-"))
            .OrderByDescending(m => m.CreatedAt).ThenByDescending(m => m.Id).Take(6).Select(m => m.Content).ToListAsync(ct);
        var replies = history.AsEnumerable().Reverse().Select(AgentContextEnvelopeRenderer.TryParse)
            .Where(e => e?.MessageType == "agent_reply" && peers.Any(p => p.Id == e.From.Id))
            .Select(e => new CliPeerReply(e!.From.DisplayName ?? e.From.Id, e.Context.Text[..Math.Min(4000, e.Context.Text.Length)]))
            .ToArray();
        return new(peers, replies);
    }

    public async Task SendAsync(string peerId, string text, CancellationToken ct)
    {
        var s = turn.Session;
        if (turn.Origin is not BridgeOrigin.UserChat || s.ActorId is not { } actor || peerId == s.AgentId ||
            catalog.Contact(s.WorkspaceId, actor, s.AgentId) is not { } from ||
            catalog.Contact(s.WorkspaceId, actor, peerId) is not { } to)
            throw new UnauthorizedAccessException();
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var destination = await MainSessionAsync(services, s.WorkspaceId, actor, peerId, ct);
        var id = "cli-dm-" + ExternalToolRuntimeBridge.Key(turn.TurnId)[..40];
        await services.GetRequiredService<IExecutionJournal>().AppendOutputAsync(lease, [
            new NewConversationEvent(id + "-send", "cli.peer.sending", 1, s.WorkspaceId, turn.TurnId,
                lease.CommandId, lease.RunId, null, id, null, null, JsonSerializer.SerializeToElement(new { recipient = peerId }),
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

    internal static async Task<string> MainSessionAsync(IServiceProvider sp, string workspace, string actor,
        string agent, CancellationToken ct)
    {
        var resolver = sp.GetRequiredService<AgentMainSessionResolver>();
        var session = await resolver.ResolveAsync(workspace, actor, agent, ct);
        if (session == null)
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
        if (sender == recipient || catalog.Contact(workspace, actor, sender) is not { } from ||
            catalog.Contact(workspace, actor, recipient) is not { } to)
            throw new MessageTargetUnavailableException(recipient);
        string destination;
        try { destination = await StudioCliPeerMailbox.MainSessionAsync(services, workspace, actor, recipient, ct); }
        catch (UnauthorizedAccessException) { throw new MessageTargetUnavailableException(recipient); }
        var id = "cli-dm-reply-" + ExternalToolRuntimeBridge.Key(requestId)[..40];
        var envelope = StudioCliPeerMailbox.Envelope(workspace, destination, id, from, to, text, true)
            with { ReplyToMessageId = requestId, CorrelationId = requestId };
        await notifications.AcceptAsync(new(workspace, destination, recipient, id,
            AgentContextEnvelopeRenderer.RenderForAgent(envelope), envelope.CreatedAt, actor,
            AgentContextEnvelopeRenderer.FlattenMetadata(envelope), requestId, requestId), ct);
    }
}
