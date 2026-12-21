using System.Text.Json;
using System.Text.Json.Serialization;
using PuddingCode.Platform;

namespace PuddingPlatform.Services.AgentChat;

internal sealed record PublicSessionEvent(
    string EventId, string ConversationId, long Sequence, string Type, int SchemaVersion,
    string? CommandId, string? TurnId, string? RunId, string? MessageId, DateTimeOffset OccurredAt,
    JsonElement Payload, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Replay)
{
    public static PublicSessionEvent FromHistory(ConversationEvent evt) =>
        Map(SessionEventStreamService.ToEnvelope(evt), null);

    public static PublicSessionEvent FromStream(SessionEventEnvelope envelope) =>
        Map(envelope, envelope.IsReplay);

    private static PublicSessionEvent Map(SessionEventEnvelope e, bool? replay) =>
        new(e.EventId, e.ConversationId ?? e.SessionId, e.Sequence, e.EventType, e.SchemaVersion,
            e.CommandId, e.TurnId, e.RunId, e.MessageId, e.OccurredAt, e.Payload, replay);
}
