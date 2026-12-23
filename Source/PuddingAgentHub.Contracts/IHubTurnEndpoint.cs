using System.Text.Json.Serialization;

namespace PuddingAgentHub.Contracts;

// The wire accepts no sender, actor, workspace, cause, or budget override.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record HubSendRequest(string OperationId, string To, string Text);

public sealed record HubMessage(string Id, HubPrincipal From, HubPrincipal To, string Text, string TurnId,
    string RootCauseId, string CausationId, int HopCount, DateTimeOffset CreatedAt)
{
    public string ContentOrigin => "peer";
}

public enum HubEventKind
{
    MessageSent, MessageDelivered, MessageRead, AskOpened, AskAnswered, HandoffSubmitted,
    HandoffAccepted, HandoffRejected, BlockerReported, DeliveryRejected, ToolInvoked
}

public sealed record HubEvent(string Id, HubEventKind Kind, string? MessageId, HubPrincipal Actor,
    string TurnId, string RootCauseId, string CausationId, DateTimeOffset OccurredAt, HubError? Reason = null);

/// <summary>Turn-bound capability shared by MCP, Skill/CLI and terminal adapters.</summary>
public interface IHubTurnEndpoint
{
    HubScope WhoAmI();
    IReadOnlyList<HubPeer> ListPeers();
    HubMessage Send(HubSendRequest request);
    IReadOnlyList<HubMessage> ReadInbox(int limit = 50);
    void Acknowledge(string messageId);
}
