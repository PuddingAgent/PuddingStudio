using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PuddingCliRuntime;
using PuddingChatScope;
using PuddingCode.Tasks;
using PuddingCode.Configuration;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingPlatform.Services.AgentChat;
using PuddingPlatform.Services.MessageFabric;
using PuddingPlatform.Services.Tasks;
using PuddingRuntime.Services.Messaging;

namespace PuddingHost.Services;

/// <summary>Resolve a delivery under its verified source account, never under an agent id.</summary>
internal sealed class StudioCliInboxRouteResolver(StudioCliCatalog catalog, PlatformDbContext db,
    ChannelDevelopmentTrust trust, AgentMainSessionResolver sessions, IServiceProvider services) : ICliInboxRouteResolver
{
    private static readonly string HeartbeatPrincipal =
        MessagePrincipalIdentity.FromSender(MessageEndpointKinds.System, "heartbeat");

    public async Task<CliInboxRoute?> ResolveAsync(MessageInboxItem item, CancellationToken ct)
    {
        var workspace = item.WorkspaceId;
        var sender = item.From.Id;
        var target = item.Target.Id;
        if (item.From is { Kind: MessageEndpointKinds.System, Id: TaskInstructionEnvelope.FromSystemId })
        {
            if (!target.StartsWith("crew.", StringComparison.Ordinal))
                return await ResolveResidentAssignmentAsync(item, ct);

            return await ResolveCrewAssignmentAsync(item, ct);
        }
        if (item.From.Kind == MessageEndpointKinds.ExternalAgent &&
            item.RoomId == LocalHubBackend.Room)
        {
            var binding = services.GetRequiredService<PuddingMcpHub.ExternalAgentBindingStore>().Find(workspace, sender);
            if (binding is not { Enabled: true, TokenActive: true } ||
                !binding.AllowedHubPermissions.Contains(PuddingMcpServer.Contracts.McpPermissionGroups.PeerMessaging) ||
                item.MessageId != item.CorrelationId || item.MessageId != item.CausationId ||
                item.Target.WorkspaceId != workspace || item.From.WorkspaceId != workspace ||
                await WorkspaceAccessQuery.FindUserTypeAsync(db, workspace, binding.ActorId, WorkspaceAccessPolicy.Manage, ct) == null ||
                !await db.Workspaces.AnyAsync(w => w.WorkspaceId == workspace && !w.IsFrozen, ct) ||
                await services.GetRequiredService<ILocalHubContact>().DriverAsync(workspace, binding.ActorId, target, ct) is not { } driver)
                throw new UnauthorizedAccessException();
            // Built-ins use the external principal, never the binding owner's interactive user identity.
            if (driver == "api") return null;
            return new(binding.ActorId, await StudioCliPeerMailbox.MainSessionAsync(services, workspace, binding.ActorId, target, ct), item.Target.DisplayName ?? target);
        }
        if (item.From.Kind == MessageEndpointKinds.User)
            return await ResolveUserDeliveryAsync(item, ct);

        var commands = db.ChatExecutionCommands.AsNoTracking().Where(c => c.WorkspaceId == workspace &&
            c.SessionId == item.ConversationId && c.AgentInstanceId == sender);
        var source = string.IsNullOrWhiteSpace(item.CausationId) ? null : await commands
            .SingleOrDefaultAsync(c => c.CommandId == item.CausationId, ct);

        // A reply turn runs as the peer. Only a deliberate send back to that same
        // peer may use the original contact route. Never grant the turn user privileges.
        // Follow strictly older, persisted requests and revalidate the root proof below.
        while (source?.UserId == MessagePrincipalIdentity.FromSender(MessageEndpointKinds.Agent, target))
        {
            var facts = TryDeserializeMetadata(source.MetadataJson);
            if (facts is null
                || !MessageDeliveryPolicy.IsReplyFollowUp(facts)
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

        if (source?.UserId == HeartbeatPrincipal)
            return await ResolveHeartbeatRouteAsync(item, source, ct);

        if (source is not null && TryReadAgentReplyPeerId(source, out var peerId, out var peerMetadata))
            return await ResolveAgentReplyRouteAsync(item, source, peerId, peerMetadata, ct);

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

    private async Task<CliInboxRoute> ResolveResidentAssignmentAsync(MessageInboxItem item, CancellationToken ct)
    {
        var workspace = item.WorkspaceId;
        var target = item.Target.Id;
        var task = item.Metadata.GetValueOrDefault("task_id");
        var assignment = item.Metadata.GetValueOrDefault("assignment_id");
        if (item.Target.Kind != MessageEndpointKinds.Agent || item.Target.WorkspaceId != workspace ||
            item.From.WorkspaceId != workspace || item.HandlingMode != MessageDeliveryHandlingModes.Execute ||
            string.IsNullOrWhiteSpace(task) || string.IsNullOrWhiteSpace(assignment) ||
            item.CorrelationId != assignment || item.CausationId != null || item.ConversationId != null ||
            item.ReplyToMessageId != null || string.IsNullOrWhiteSpace(item.ClaimedByExecutionId))
            throw new UnauthorizedAccessException("无法核实任务派单来源。");

        var key = TaskDispatchIds.BuildIdempotencyKey(task, assignment);
        if (item.MessageId != TaskDispatchIds.BuildMessageId(key))
            throw new UnauthorizedAccessException("任务派单消息标识不匹配。");

        // SendAsync publishes before CompleteDispatchAsync commits the binding.
        // An early claim must retry, never run on a reservation or a message id alone.
        var dispatch = await (
            from o in db.TaskDispatchOutbox.AsNoTracking()
            join a in db.TaskAssignmentAttempts on o.AssignmentId equals a.AttemptId
            join t in db.WorkspaceTasks on o.TaskId equals t.TaskId
            join b in db.TaskExecutionBindings on o.AssignmentId equals b.AssignmentId
            join d in db.MessageDeliveries on b.DeliveryId equals d.DeliveryId
            join m in db.RoomMessages on d.MessageId equals m.MessageId
            where o.WorkspaceId == workspace && o.TaskId == task && o.AssignmentId == assignment &&
                o.AgentId == target && o.IdempotencyKey == key && o.Status == TaskDispatchOutboxStatuses.Sent &&
                o.Origin == TaskInstructionEnvelope.OriginTaskManual &&
                a.WorkspaceId == workspace && a.TaskId == task && a.AgentId == target &&
                a.ReleasedAtUtc == null && a.Status == AssignmentAttemptStatus.Assigned &&
                t.WorkspaceId == workspace && t.ActiveAssignmentId == assignment && t.Status == WorkspaceTaskStatus.Assigned &&
                b.TaskId == task && b.DeliveryId == item.DeliveryId &&
                d.WorkspaceId == workspace && d.TargetKind == MessageEndpointKinds.Agent && d.TargetId == target &&
                d.Status == MessageDeliveryStatuses.Delivering && d.ClaimedByExecutionId == item.ClaimedByExecutionId &&
                d.HandlingMode == MessageDeliveryHandlingModes.Execute && d.MessageId == item.MessageId &&
                m.WorkspaceId == workspace && m.FromKind == MessageEndpointKinds.System &&
                m.FromId == TaskInstructionEnvelope.FromSystemId && m.Audience == MessageAudiences.Direct &&
                m.Visibility == MessageVisibilities.System && m.RoomId == item.RoomId
            select new { o.EnvelopePayload, t.Version }).SingleOrDefaultAsync(ct)
            ?? throw new UnauthorizedAccessException("任务派单未绑定或已失效。");

        // Reconstruct the actual instruction, including launch notes, from the dispatcher snapshot.
        var snapshot = TaskDispatchSerialization.Deserialize(dispatch.EnvelopePayload);
        var expected = (snapshot with { ExpectedVersion = dispatch.Version }).ToMessageEnvelope();
        if (snapshot.WorkspaceId != workspace || snapshot.AgentId != target || snapshot.TaskId != task ||
            snapshot.AssignmentId != assignment || snapshot.IdempotencyKey != key ||
            snapshot.Origin != TaskInstructionEnvelope.OriginTaskManual || item.Content != expected.Content ||
            item.From.DisplayName != expected.From.DisplayName || item.Priority != expected.Priority ||
            item.Metadata.Count != expected.Metadata.Count ||
            expected.Metadata.Any(pair => item.Metadata.GetValueOrDefault(pair.Key) != pair.Value))
            throw new UnauthorizedAccessException("任务指令与派单记录不符。");

        // The installation owner authorizes the CLI lease only. The sender stays system/task-orchestrator.
        var files = services.GetRequiredService<ITaskCrewAgentService>();
        if (await files.ReadCallerAsync(workspace, target, ct) is not
                { Lifecycle: null or "Resident", BoundTaskId: null, IsEnabled: true, IsFrozen: false, ReclaimedAtUtc: null } ||
            ResolveCliBindingOwner(workspace, target) is not { Length: > 0 } actor ||
            await WorkspaceAccessQuery.FindUserTypeAsync(db, workspace, actor, WorkspaceAccessPolicy.Write, ct) is null ||
            catalog.Find(workspace, target, actor, out _) is null ||
            await catalog.ContactAsync(workspace, actor, target, sessions, ct) is not { } contact)
            throw new UnauthorizedAccessException("无法核实派单智能体或 CLI 账号。");

        var session = await StudioCliPeerMailbox.MainSessionAsync(services, workspace, actor, target, ct);
        return new(actor, session, contact.Name) { AssignmentId = assignment };
    }

    private async Task<CliInboxRoute> ResolveCrewAssignmentAsync(MessageInboxItem item, CancellationToken ct)
    {
        var workspace = item.WorkspaceId;
        var target = item.Target.Id;
        var task = item.Metadata.GetValueOrDefault("task_id");
        var assignment = item.Metadata.GetValueOrDefault("assignment_id");
        if (item.Target.Kind != MessageEndpointKinds.Agent || item.Target.WorkspaceId != workspace ||
            item.From.WorkspaceId != workspace || item.HandlingMode != MessageDeliveryHandlingModes.Execute ||
            string.IsNullOrWhiteSpace(task) || string.IsNullOrWhiteSpace(assignment) ||
            item.CorrelationId != assignment || item.CausationId != null || item.ConversationId != null ||
            item.ReplyToMessageId != null || string.IsNullOrWhiteSpace(item.ClaimedByExecutionId))
            throw new UnauthorizedAccessException("无法核实施工队任务派单来源。");

        var key = TaskDispatchIds.BuildIdempotencyKey(task, assignment);
        if (item.MessageId != TaskDispatchIds.BuildMessageId(key))
            throw new UnauthorizedAccessException("施工队任务派单消息标识不匹配。");

        var files = services.GetRequiredService<ITaskCrewAgentService>();
        if (await files.ReadCallerAsync(workspace, target, ct) is not
            { Lifecycle: "TaskBound", IsEnabled: true, IsFrozen: false, ReclaimedAtUtc: null,
                BoundTaskId: { } bound, Crew.OwnerId: { } owner } agent)
            throw new UnauthorizedAccessException("施工队任务指派已失效。");

        // SendAsync publishes before CompleteDispatchAsync commits the binding.
        // An early claim must retry, never run on a reservation or a message id alone.
        var dispatch = await (
            from o in db.TaskDispatchOutbox.AsNoTracking()
            join a in db.TaskAssignmentAttempts on o.AssignmentId equals a.AttemptId
            join t in db.WorkspaceTasks on o.TaskId equals t.TaskId
            join b in db.TaskExecutionBindings on o.AssignmentId equals b.AssignmentId
            join d in db.MessageDeliveries on b.DeliveryId equals d.DeliveryId
            join m in db.RoomMessages on d.MessageId equals m.MessageId
            where o.WorkspaceId == workspace && o.TaskId == task && o.AssignmentId == assignment &&
                o.AgentId == target && o.IdempotencyKey == key && o.Status == TaskDispatchOutboxStatuses.Sent &&
                o.Origin == TaskInstructionEnvelope.OriginTaskManual &&
                a.WorkspaceId == workspace && a.TaskId == task && a.AgentId == target &&
                a.ReleasedAtUtc == null && a.Status == AssignmentAttemptStatus.Assigned &&
                t.WorkspaceId == workspace && t.ActiveAssignmentId == assignment && t.Status == WorkspaceTaskStatus.Assigned &&
                (t.TaskId == bound || t.ParentTaskId == bound) &&
                b.TaskId == task && b.DeliveryId == item.DeliveryId &&
                d.WorkspaceId == workspace && d.TargetKind == MessageEndpointKinds.Agent && d.TargetId == target &&
                d.Status == MessageDeliveryStatuses.Delivering && d.ClaimedByExecutionId == item.ClaimedByExecutionId &&
                d.HandlingMode == MessageDeliveryHandlingModes.Execute && d.MessageId == item.MessageId &&
                m.WorkspaceId == workspace && m.FromKind == MessageEndpointKinds.System &&
                m.FromId == TaskInstructionEnvelope.FromSystemId && m.Audience == MessageAudiences.Direct &&
                m.Visibility == MessageVisibilities.System && m.RoomId == item.RoomId
            select new { o.EnvelopePayload, t.Version }).SingleOrDefaultAsync(ct)
            ?? throw new UnauthorizedAccessException("施工队任务指派未绑定或已失效。");

        // MessageSystem stamps canonical_turn=true for crew.* task instructions.
        var snapshot = TaskDispatchSerialization.Deserialize(dispatch.EnvelopePayload);
        var expected = (snapshot with { ExpectedVersion = dispatch.Version }).ToMessageEnvelope();
        var expectedMetadata = new Dictionary<string, string>(expected.Metadata, StringComparer.Ordinal)
        {
            [MessageDeliveryPolicy.CanonicalTurnMetadataKey] = "true",
        };
        if (snapshot.WorkspaceId != workspace || snapshot.AgentId != target || snapshot.TaskId != task ||
            snapshot.AssignmentId != assignment || snapshot.IdempotencyKey != key ||
            snapshot.Origin != TaskInstructionEnvelope.OriginTaskManual || item.Content != expected.Content ||
            item.From.DisplayName != expected.From.DisplayName || item.Priority != expected.Priority ||
            item.Metadata.Count != expectedMetadata.Count ||
            expectedMetadata.Any(pair => item.Metadata.GetValueOrDefault(pair.Key) != pair.Value))
            throw new UnauthorizedAccessException("施工队任务指令与派单记录不符。");

        if (await WorkspaceAccessQuery.FindUserTypeAsync(db, workspace, owner, WorkspaceAccessPolicy.Write, ct) is null)
            throw new UnauthorizedAccessException("无法核实施工队账号权限。");
        if (agent.CliBinding != null &&
            (catalog.Find(workspace, target, owner, out _) is null ||
             await catalog.ContactAsync(workspace, owner, target, sessions, ct) is null))
            throw new UnauthorizedAccessException("无法核实施工队绑定的 CLI 账号。");

        var binding = await services.GetRequiredService<IScopedChatSessionService>()
            .EnsureSessionAsync(new(workspace, owner, SessionScope.TaskBound, target, bound), ct: ct);
        if (binding is not { ReadOnly: false }) throw new UnauthorizedAccessException("任务会话不可写。");
        return new(owner, binding.SessionId, agent.DisplayName ?? target) { AssignmentId = assignment };
    }

    private async Task<CliInboxRoute> ResolveUserDeliveryAsync(MessageInboxItem item, CancellationToken ct)
    {
        // Both controllers persist the authenticated sender. Never substitute the installation owner
        // or accept an actor from user-supplied metadata.
        var workspace = item.WorkspaceId;
        var actor = item.From.Id;
        var target = item.Target.Id;
        var source = item.Metadata.GetValueOrDefault("source");
        string? discussionPrompt = null;
        if (source == "task_discussion" && item.Metadata.GetValueOrDefault("taskId") is { Length: > 0 } taskId)
        {
            var invitation = await TaskDiscussionService.ReadInvitationAsync(db, workspace, taskId, item.MessageId, actor, ct);
            if (invitation == null || invitation.To.Single().Id != target || invitation.RoomId != item.RoomId
                || invitation.Content != item.Content || invitation.Metadata.Count != item.Metadata.Count
                || invitation.Metadata.Any(pair => item.Metadata.GetValueOrDefault(pair.Key) != pair.Value))
                throw new UnauthorizedAccessException("无法核实任务留言或邀请对象。");
            discussionPrompt = invitation.Content;
        }
        else if (source != "workspace_message_api")
        {
            throw new UnauthorizedAccessException("无法核实用户消息来源。");
        }

        if (item.Target.Kind != MessageEndpointKinds.Agent
            || await WorkspaceAccessQuery.FindUserTypeAsync(db, workspace, actor, WorkspaceAccessPolicy.Write, ct) is null
            || catalog.Find(workspace, target, actor, out _) is null
            || await catalog.ContactAsync(workspace, actor, target, sessions, ct) is not { } contact)
            throw new UnauthorizedAccessException("无法核实用户权限或 CLI 账号。");

        var session = await StudioCliPeerMailbox.MainSessionAsync(services, workspace, actor, target, ct);
        return new(actor, session, contact.Name) { DiscussionPrompt = discussionPrompt };
    }

    /// <summary>
    /// A system heartbeat turn runs under the synthetic heartbeat principal, never a user session.
    /// Route to a same-workspace CLI peer under the peer's CLI binding owner only after verifying:
    /// 1) target has a valid CLI binding owned in this workspace;
    /// 2) source carries trusted message_fabric system/heartbeat ingress metadata whose deterministic
    ///    turn ids and durable RoomMessage + MessageDelivery facts match (workspace, sender);
    /// 3) the CLI binding owner is enabled with workspace write access; and
    /// 4) both sender (including its exact main session origin) and target belong to that same owner.
    /// </summary>
    private async Task<CliInboxRoute?> ResolveHeartbeatRouteAsync(
        MessageInboxItem item, ChatExecutionCommandEntity source, CancellationToken ct)
    {
        var workspace = item.WorkspaceId;
        var sender = item.From.Id;
        var target = item.Target.Id;
        var actor = ResolveCliBindingOwner(workspace, target);
        if (actor == null) return null;

        if (catalog.Find(workspace, target, actor, out _) == null) return null;
        if (item.ConversationId is not { } origin || sender == target)
            throw new UnauthorizedAccessException("无法核实发信会话。");

        var metadata = JsonSerializer.Deserialize<Dictionary<string, string>>(source.MetadataJson ?? "{}");
        if (!await IsVerifiedHeartbeatTurnAsync(workspace, sender, source, metadata, ct))
            throw new UnauthorizedAccessException("无法核实心跳发信来源。");

        if (await WorkspaceAccessQuery.FindUserTypeAsync(db, workspace, actor, WorkspaceAccessPolicy.Write, ct) is null ||
            await catalog.ContactAsync(workspace, actor, sender, sessions, ct) == null ||
            await StudioCliPeerMailbox.MainSessionAsync(services, workspace, actor, sender, ct, false) != origin ||
            await catalog.ContactAsync(workspace, actor, target, sessions, ct) is not { } contact)
            throw new UnauthorizedAccessException("无法核实心跳发信归属或对方不在可联系的智能体中。");

        var session = await StudioCliPeerMailbox.MainSessionAsync(services, workspace, actor, target, ct);
        return new(actor, session, contact.Name);
    }

    private async Task<bool> IsVerifiedHeartbeatTurnAsync(
        string workspace, string sender, ChatExecutionCommandEntity source,
        Dictionary<string, string>? metadata, CancellationToken ct)
    {
        if (metadata is null
            || metadata.GetValueOrDefault(MessageFabricTurnMetadata.IsIngress) != "true"
            || metadata.GetValueOrDefault(MessageFabricTurnMetadata.FromKind) != MessageEndpointKinds.System
            || metadata.GetValueOrDefault(MessageFabricTurnMetadata.FromId) != "heartbeat"
            || metadata.GetValueOrDefault(MessageFabricTurnMetadata.MessageId) is not { Length: > 0 } messageId
            || metadata.GetValueOrDefault(MessageFabricTurnMetadata.DeliveryId) is not { Length: > 0 } deliveryId)
            return false;

        if (source.UserMessageId != StableMessageFabricId("fabric-turn-message", deliveryId)
            || source.ClientRequestId != StableMessageFabricId("fabric-turn-request", deliveryId))
            return false;

        return await (
            from message in db.RoomMessages.AsNoTracking()
            join delivery in db.MessageDeliveries.AsNoTracking() on message.MessageId equals delivery.MessageId
            where message.WorkspaceId == workspace
                && message.MessageId == messageId
                && message.FromKind == MessageEndpointKinds.System
                && message.FromId == "heartbeat"
                && delivery.WorkspaceId == workspace
                && delivery.DeliveryId == deliveryId
                && delivery.TargetKind == MessageEndpointKinds.Agent
                && delivery.TargetId == sender
                && delivery.HandlingMode == MessageDeliveryHandlingModes.Execute
                && (delivery.Status == MessageDeliveryStatuses.Delivered
                    || delivery.Status == MessageDeliveryStatuses.Delivering)
            select delivery.Id).AnyAsync(ct);
    }

    /// <summary>
    /// A peer reply turn runs under the synthetic peer principal <c>fabric:&lt;H(agent, peerId)&gt;</c>,
    /// never a user session. Route to a same-workspace CLI peer under the target CLI binding owner
    /// only after verifying:
    /// 1) target has a valid CLI binding owned in this workspace;
    /// 2) source carries trusted message_fabric agent_reply ingress metadata whose principal,
    ///    deterministic turn ids, and durable RoomMessage + MessageDelivery facts match (workspace, peerId, sender);
    /// 3) the CLI binding owner is enabled with current workspace write access; and
    /// 4) peerId (registered in this workspace), sender (including its exact main session origin),
    ///    and target all belong to that same owner.
    /// </summary>
    private async Task<CliInboxRoute?> ResolveAgentReplyRouteAsync(
        MessageInboxItem item, ChatExecutionCommandEntity source, string peerId,
        Dictionary<string, string> metadata, CancellationToken ct)
    {
        var workspace = item.WorkspaceId;
        var sender = item.From.Id;
        var target = item.Target.Id;
        var actor = ResolveCliBindingOwner(workspace, target);
        if (actor == null) return null;

        if (catalog.Find(workspace, target, actor, out _) == null) return null;
        if (item.ConversationId is not { } origin || sender == target || peerId == sender || !IsSafeAgentId(peerId))
            throw new UnauthorizedAccessException("无法核实发信会话。");

        if (!await IsVerifiedAgentReplyTurnAsync(workspace, sender, peerId, source, metadata, ct))
            throw new UnauthorizedAccessException("无法核实同伴回信发信来源。");

        if (await WorkspaceAccessQuery.FindUserTypeAsync(db, workspace, actor, WorkspaceAccessPolicy.Write, ct) is null ||
            await catalog.ContactAsync(workspace, actor, peerId, sessions, ct) == null ||
            await catalog.ContactAsync(workspace, actor, sender, sessions, ct) == null ||
            await StudioCliPeerMailbox.MainSessionAsync(services, workspace, actor, sender, ct, false) != origin ||
            await catalog.ContactAsync(workspace, actor, target, sessions, ct) is not { } contact)
            throw new UnauthorizedAccessException("无法核实同伴回信发信归属或对方不在可联系的智能体中。");

        var session = await StudioCliPeerMailbox.MainSessionAsync(services, workspace, actor, target, ct);
        return new(actor, session, contact.Name);
    }

    private async Task<bool> IsVerifiedAgentReplyTurnAsync(
        string workspace, string sender, string peerId, ChatExecutionCommandEntity source,
        Dictionary<string, string> metadata, CancellationToken ct)
    {
        if (source.UserId != MessagePrincipalIdentity.FromSender(MessageEndpointKinds.Agent, peerId)
            || metadata.GetValueOrDefault(MessageFabricTurnMetadata.IsIngress) != "true"
            || metadata.GetValueOrDefault(MessageFabricTurnMetadata.FromKind) != MessageEndpointKinds.Agent
            || metadata.GetValueOrDefault(MessageFabricTurnMetadata.FromId) != peerId
            || !MessageDeliveryPolicy.IsReplyFollowUp(metadata)
            || metadata.GetValueOrDefault(MessageFabricTurnMetadata.MessageId) is not { Length: > 0 } messageId
            || metadata.GetValueOrDefault(MessageFabricTurnMetadata.DeliveryId) is not { Length: > 0 } deliveryId)
            return false;

        if (source.UserMessageId != StableMessageFabricId("fabric-turn-message", deliveryId)
            || source.ClientRequestId != StableMessageFabricId("fabric-turn-request", deliveryId))
            return false;

        var persisted = await (
            from message in db.RoomMessages.AsNoTracking()
            join delivery in db.MessageDeliveries.AsNoTracking() on message.MessageId equals delivery.MessageId
            where message.WorkspaceId == workspace
                && message.MessageId == messageId
                && message.FromKind == MessageEndpointKinds.Agent
                && message.FromId == peerId
                && delivery.WorkspaceId == workspace
                && delivery.DeliveryId == deliveryId
                && delivery.TargetKind == MessageEndpointKinds.Agent
                && delivery.TargetId == sender
                && delivery.HandlingMode == MessageDeliveryHandlingModes.Execute
                && (delivery.Status == MessageDeliveryStatuses.Delivered
                    || delivery.Status == MessageDeliveryStatuses.Delivering)
            select new { message.MetadataJson, message.ReplyToMessageId }).FirstOrDefaultAsync(ct);
        if (persisted is null)
            return false;

        var roomMetadata = TryDeserializeMetadata(persisted.MetadataJson);
        if (!MessageDeliveryPolicy.IsReplyFollowUp(roomMetadata))
            return false;

        var expectedReplyTo = metadata.GetValueOrDefault(MessageFabricTurnMetadata.ReplyToMessageId)
            ?? metadata.GetValueOrDefault("reply_to_message_id");
        if (!string.IsNullOrWhiteSpace(persisted.ReplyToMessageId)
            && !string.Equals(persisted.ReplyToMessageId, expectedReplyTo, StringComparison.Ordinal))
            return false;

        return true;
    }

    private static bool TryReadAgentReplyPeerId(
        ChatExecutionCommandEntity source, out string peerId, out Dictionary<string, string> metadata)
    {
        peerId = string.Empty;
        metadata = TryDeserializeMetadata(source.MetadataJson) ?? [];
        if (metadata.Count == 0
            || metadata.GetValueOrDefault(MessageFabricTurnMetadata.IsIngress) != "true"
            || metadata.GetValueOrDefault(MessageFabricTurnMetadata.FromKind) != MessageEndpointKinds.Agent
            || metadata.GetValueOrDefault(MessageFabricTurnMetadata.FromId) is not { Length: > 0 } fromId
            || !MessageDeliveryPolicy.IsReplyFollowUp(metadata)
            || source.UserId != MessagePrincipalIdentity.FromSender(MessageEndpointKinds.Agent, fromId))
            return false;

        peerId = fromId;
        return true;
    }

    private static Dictionary<string, string>? TryDeserializeMetadata(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsSafeAgentId(string id) =>
        !string.IsNullOrWhiteSpace(id) && id is not ("." or "..") && Path.GetFileName(id) == id;

    private string? ResolveCliBindingOwner(string workspace, string target)
    {
        if (!IsSafeAgentId(target))
            throw new ArgumentException("Invalid agent ID.", nameof(target));

        var paths = services.GetRequiredService<PuddingDataPaths>();
        AgentInstanceManifest? manifest = null;
        var file = Path.Combine(paths.AgentInstanceRoot(target), "manifest.json");
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            manifest = JsonSerializer.Deserialize<AgentInstanceManifest>(stream, JsonSerializerOptions.Web)
                ?? throw new InvalidDataException("Invalid agent manifest.");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }

        if (manifest?.CliBinding is { } binding)
        {
            if (manifest.WorkspaceId != workspace || manifest.AgentInstanceId != target ||
                string.IsNullOrWhiteSpace(binding.ActorId) ||
                !File.Exists(paths.WorkspaceAgentRefFile(workspace, target)))
                throw new UnauthorizedAccessException("当前账号无权使用此智能体绑定的 CLI 安装。");
            return binding.ActorId;
        }

        // Legacy direct binding in studio-cli.json without manifest.CliBinding.
        var configFile = paths.SystemConfigFile("studio-cli.json");
        try
        {
            using var stream = new FileStream(configFile, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var entries = JsonSerializer.Deserialize<StudioCliInstallation[]>(stream, JsonSerializerOptions.Web)
                ?? throw new InvalidDataException("Invalid CLI installation list.");
            return entries.SingleOrDefault(i => i.WorkspaceId == workspace && i.AgentId == target)?.ActorId;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static string StableMessageFabricId(string prefix, string value)
    {
        var hash = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes($"{prefix}\n{value}")))
            .ToLowerInvariant();
        return $"{prefix}:{hash[..32]}";
    }
}
