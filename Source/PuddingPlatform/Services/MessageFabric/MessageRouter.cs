using System.Security.Cryptography;
using System.Text;
using PuddingCode.Abstractions;
using PuddingCode.Models;

namespace PuddingPlatform.Services.MessageFabric;

/// <summary>
/// Pure message router that converts a message envelope into one room transcript draft
/// plus per-target delivery drafts.
/// </summary>
public sealed class MessageRouter : IMessageRouter
{
    public Task<MessageRoutePlan> RouteAsync(
        MessageEnvelope envelope,
        IReadOnlyList<RoomParticipant> participants,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(envelope.RoomId))
            throw new InvalidOperationException("RoomId is required for room message routing.");

        var targets = ResolveTargets(envelope, participants);
        if (envelope.From.Kind == MessageEndpointKinds.Agent && envelope.From.Id.StartsWith("crew.", StringComparison.Ordinal)
            && targets.Any(t => t.Kind == MessageEndpointKinds.Agent && t.Id.StartsWith("crew.", StringComparison.Ordinal)))
            throw new MessageTargetUnavailableException(envelope.From.Id);
        // Fill in the workspace name on both the initial message and the projected reply.
        var sender = envelope.From;
        if (sender.Kind == MessageEndpointKinds.Agent && string.IsNullOrWhiteSpace(sender.DisplayName))
        {
            var name = participants.FirstOrDefault(p => p.Kind == sender.Kind && p.EndpointId == sender.Id)?.DisplayName;
            if (!string.IsNullOrWhiteSpace(name)) sender = sender with { DisplayName = name };
        }
        var handlingMode = MessageDeliveryPolicy.ResolveHandlingMode(envelope.Metadata);
        var deliveries = targets.Select(target => new MessageDeliveryDraft
        {
            // Stable per (message,target) so a reply projector may safely retry
            // after a process crash without creating duplicate connector work.
            DeliveryId = CreateDeliveryId(envelope.MessageId, target),
            MessageId = envelope.MessageId,
            Target = target,
            Priority = envelope.Priority,
            HandlingMode = target.Kind.Equals(MessageEndpointKinds.Agent, StringComparison.OrdinalIgnoreCase)
                || target.Kind == MessageEndpointKinds.ExternalAgent
                ? handlingMode
                : MessageDeliveryHandlingModes.Execute,
        }).ToList();

        return Task.FromResult(new MessageRoutePlan
        {
            MessageId = envelope.MessageId,
            RoomMessage = new RoomMessageDraft
            {
                RoomId = envelope.RoomId,
                MessageId = envelope.MessageId,
                From = sender,
                Audience = envelope.Audience,
                Visibility = envelope.Visibility,
                Content = envelope.Content,
                CreatedAt = envelope.CreatedAt,
                ConversationId = envelope.ConversationId,
                ReplyToMessageId = envelope.ReplyToMessageId,
                CorrelationId = envelope.CorrelationId,
                CausationId = envelope.CausationId,
                Metadata = envelope.Metadata,
            },
            Deliveries = deliveries,
        });
    }

    private static string CreateDeliveryId(string messageId, MessageAddress target)
    {
        var value = $"{messageId}\n{target.Kind.ToLowerInvariant()}\n{target.Id}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))
            .ToLowerInvariant()[..32];
    }

    private static IReadOnlyList<MessageAddress> ResolveTargets(
        MessageEnvelope envelope,
        IReadOnlyList<RoomParticipant> participants)
    {
        if (string.Equals(envelope.Audience, MessageAudiences.Broadcast, StringComparison.OrdinalIgnoreCase))
        {
            var targets = participants
                .Where(p => p.Kind == MessageEndpointKinds.Agent
                    && p.CanReceive
                    && !string.Equals(p.Status, "disabled", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(p.EndpointId, envelope.From.Id, StringComparison.Ordinal))
                .Select(p => new MessageAddress
                {
                    Kind = p.Kind,
                    Id = p.EndpointId,
                    WorkspaceId = envelope.From.WorkspaceId,
                    DisplayName = p.DisplayName,
                })
                .ToList();

            if (targets.Count == 0)
                throw new InvalidOperationException("No other agents in this room can receive broadcast messages.");

            return targets;
        }

        return envelope.To
            .Where(target => target.Kind != MessageEndpointKinds.Room)
            .Select(target => ResolveDirectTarget(target, participants))
            .GroupBy(target => $"{target.Kind}:{target.Id}", StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();
    }

    private static MessageAddress ResolveDirectTarget(
        MessageAddress target,
        IReadOnlyList<RoomParticipant> participants)
    {
        if (!string.Equals(target.Kind, MessageEndpointKinds.Agent, StringComparison.OrdinalIgnoreCase))
            return target;

        var external = participants.FirstOrDefault(participant =>
            participant.Kind == MessageEndpointKinds.ExternalAgent && participant.CanReceive
            && string.Equals(participant.EndpointId, target.Id, StringComparison.Ordinal));
        if (external is not null)
            return target with { Kind = external.Kind, DisplayName = external.DisplayName };

        var matches = participants
            .Where(participant => string.Equals(participant.Kind, MessageEndpointKinds.Agent, StringComparison.OrdinalIgnoreCase))
            .Where(participant => participant.CanReceive)
            .Where(participant => !string.Equals(participant.Status, "disabled", StringComparison.OrdinalIgnoreCase))
            .Where(participant => MatchesAgentAddress(participant, target.Id))
            .ToList();

        if (matches.Count == 1)
        {
            var match = matches[0];
            return target with
            {
                Id = match.EndpointId,
                DisplayName = target.DisplayName ?? match.DisplayName,
            };
        }

        if (matches.Count > 1)
            throw new InvalidOperationException($"Agent address '{target.Id}' is ambiguous in this workspace.");

        throw new MessageTargetUnavailableException(target.Id);
    }

    private static bool MatchesAgentAddress(RoomParticipant participant, string rawAddress)
    {
        if (string.IsNullOrWhiteSpace(rawAddress))
            return false;

        var address = rawAddress.Trim();
        return string.Equals(participant.EndpointId, address, StringComparison.OrdinalIgnoreCase)
            || participant.EndpointId.EndsWith(address, StringComparison.OrdinalIgnoreCase)
            || string.Equals(participant.DisplayName, address, StringComparison.OrdinalIgnoreCase);
    }
}
