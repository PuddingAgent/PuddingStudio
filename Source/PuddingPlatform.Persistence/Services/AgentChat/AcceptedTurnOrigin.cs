using PuddingAgentRuntimeBridge;
using PuddingCode.Abstractions;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCode.Tasks;

namespace PuddingPlatform.Services.AgentChat;

internal static class AcceptedTurnOrigin
{
    internal static BridgeOrigin ResolveBridgeOrigin(string? triggerEventId,
        IReadOnlyDictionary<string, string>? metadata)
    {
        // A task plan node is not a Workflow run. The command reader verifies the scheduler iteration.
        if (triggerEventId is not null) return new BridgeOrigin.EventTrigger(triggerEventId);
        if (metadata is null || !IsTrue(GetMetadataValue(metadata, MessageFabricTurnMetadata.IsIngress)))
            return new BridgeOrigin.UserChat();

        var sender = GetMetadataValue(metadata, MessageFabricTurnMetadata.FromKind);
        if (sender == MessageEndpointKinds.User && GetMetadataValue(metadata, MessageFabricTurnMetadata.CliDiscussionTaskId) == null)
            return new BridgeOrigin.UserChat();
        var message = GetMetadataValue(metadata, MessageFabricTurnMetadata.MessageId)
            ?? throw new InvalidDataException("Missing accepted Message Fabric identity.");
        if (sender == MessageEndpointKinds.System &&
            metadata.GetValueOrDefault(MessageFabricTurnMetadata.FromId) == TaskInstructionEnvelope.FromSystemId &&
            metadata.GetValueOrDefault(MessageFabricTurnMetadata.CliAssignmentId) is { } assignment)
        {
            if (metadata.GetValueOrDefault("assignment_id") != assignment ||
                metadata.GetValueOrDefault("task_id") is not { Length: > 0 } task ||
                TaskDispatchIds.BuildMessageId(TaskDispatchIds.BuildIdempotencyKey(task, assignment)) != message)
                throw new InvalidDataException("Invalid accepted CLI assignment.");
            return new BridgeOrigin.TaskAssignment(assignment);
        }
        return sender switch
        {
            MessageEndpointKinds.User => new BridgeOrigin.TaskDiscussion(message),
            MessageEndpointKinds.Agent or MessageEndpointKinds.ExternalAgent =>
                new BridgeOrigin.AgentDelegation(GetMetadataValue(metadata, MessageFabricTurnMetadata.CausationId) ?? message),
            MessageEndpointKinds.System or MessageEndpointKinds.Connector or MessageEndpointKinds.Room =>
                new BridgeOrigin.EventTrigger(message),
            _ => throw new InvalidDataException("Unrecognized accepted Message Fabric sender.")
        };
    }

    internal static string? GetMetadataValue(
        IReadOnlyDictionary<string, string> metadata,
        string key)
        => metadata.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : null;

    internal static bool IsTrue(string? value)
        => string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)
           || string.Equals(value, "1", StringComparison.Ordinal);
}
