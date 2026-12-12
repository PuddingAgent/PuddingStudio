using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingPlatform.Data;
using PuddingPlatform.Services;
using PuddingPlatform.Services.AgentChat;
using PuddingRuntime.Services.Messaging;

namespace PuddingHost.Services;

/// <summary>Resolve a tool-originated delivery under its verified source account, never under an agent id.</summary>
internal sealed class StudioCliInboxRouteResolver(StudioCliCatalog catalog, PlatformDbContext db,
    ChannelDevelopmentTrust trust, AgentMainSessionResolver sessions, IServiceProvider services) : ICliInboxRouteResolver
{
    public async Task<CliInboxRoute?> ResolveAsync(MessageInboxItem item, CancellationToken ct)
    {
        var workspace = item.WorkspaceId;
        var sender = item.From.Id;
        var target = item.Target.Id;
        var commands = db.ChatExecutionCommands.AsNoTracking().Where(c => c.WorkspaceId == workspace &&
            c.SessionId == item.ConversationId && c.AgentInstanceId == sender);
        var source = string.IsNullOrWhiteSpace(item.CausationId) ? null : await commands
            .SingleOrDefaultAsync(c => c.CommandId == item.CausationId, ct);

        // A reply turn runs as the peer. Only a deliberate send back to that same
        // peer may use the original contact route. Never grant the turn user privileges.
        // Follow strictly older, persisted requests and revalidate the root proof below.
        while (source?.UserId == MessagePrincipalIdentity.FromSender(MessageEndpointKinds.Agent, target))
        {
            var facts = JsonSerializer.Deserialize<Dictionary<string, string>>(source.MetadataJson ?? "{}")!;
            if (!MessageDeliveryPolicy.IsReplyFollowUp(facts)
                || facts.GetValueOrDefault(MessageFabricTurnMetadata.IsIngress) != "true"
                || facts.GetValueOrDefault(MessageFabricTurnMetadata.FromKind) != MessageEndpointKinds.Agent
                || facts.GetValueOrDefault(MessageFabricTurnMetadata.FromId) != target)
                break;
            var requestId = facts.GetValueOrDefault(MessageFabricTurnMetadata.ReplyToMessageId);
            var parentId = facts.GetValueOrDefault(MessageFabricTurnMetadata.CausationId);
            var before = source.Id;
            source = await (
                from parent in commands
                join request in db.RoomMessages on parent.CommandId equals request.CausationId
                join delivery in db.MessageDeliveries on request.MessageId equals delivery.MessageId
                where parent.Id < before && parent.CommandId == parentId
                    && request.WorkspaceId == workspace && request.ConversationId == item.ConversationId
                    && request.MessageId == requestId && request.FromKind == MessageEndpointKinds.Agent
                    && request.FromId == sender && delivery.WorkspaceId == workspace
                    && delivery.TargetKind == MessageEndpointKinds.Agent && delivery.TargetId == target
                    && delivery.HandlingMode == MessageDeliveryHandlingModes.Execute
                    && delivery.Status == MessageDeliveryStatuses.Delivered
                select parent).SingleOrDefaultAsync(ct);
        }

        // A missing/foreign account for a CLI binding is rejected by Find. Only an actual
        // built-in recipient may continue to API profile and model validation.
        if (catalog.Find(workspace, target, source?.UserId, out _) == null) return null;
        if (source?.UserId is not { } actor || item.ConversationId is not { } origin || sender == target)
            throw new UnauthorizedAccessException("无法核实发信会话。");
        var metadata = JsonSerializer.Deserialize<Dictionary<string, string>>(source.MetadataJson ?? "{}");
        var proof = trust.Verify(metadata, workspace, sender, origin, source.UserMessageId, actor);
        if (proof == null || proof.User != actor ||
            await trust.ResolveAsync(workspace, sender, proof.Source, ct) != actor ||
            await catalog.ContactAsync(workspace, actor, sender, sessions, ct) == null ||
            await StudioCliPeerMailbox.MainSessionAsync(services, workspace, actor, sender, ct, false) != origin ||
            await catalog.ContactAsync(workspace, actor, target, sessions, ct) is not { } contact)
            throw new UnauthorizedAccessException("无法核实发信账号或对方不在可联系的智能体中。");

        var session = await StudioCliPeerMailbox.MainSessionAsync(services, workspace, actor, target, ct);
        return new(actor, session, contact.Name);
    }
}
