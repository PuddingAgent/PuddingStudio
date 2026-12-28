namespace PuddingAgentHub.Contracts;

public sealed record HubPrincipal(string WorkspaceId, string ActorId, string AgentId);
public sealed record HubPeer(HubPrincipal Identity, string DisplayName, string Role, string Source, bool Online)
{
    public string PeerScope => "current_turn";
}

public enum HubMode { Standalone, Team, Workflow }

[Flags]
public enum HubPermissions { None = 0, Discover = 1, Send = 2, ReadInbox = 4, AssignedTasks = 8, TaskDiscussion = 16, ManageTasks = 32, ManageAgents = 64 }

/// <summary>Issued by the trusted turn scheduler. Each permitted peer is resolved in the principal's workspace and account.</summary>
public sealed record HubScope(HubPrincipal Principal, string SessionId, string TurnId, int Attempt,
    HubMode Mode, string Role, string WorkingDirectory, HubPermissions Permissions, IReadOnlyList<string> PeerIds,
    DateTimeOffset ExpiresAt, int HopBudget, int MessageBudget, string? TaskId = null, string? RunId = null, string? NodeId = null)
{
    public string PeerScope => "current_turn";
}

public enum HubError
{
    InvalidRequest, Forbidden, TurnClosed, TurnBusy, AttemptConflict, OperationConflict,
    HopBudgetExceeded, MessageBudgetExceeded, RateLimited,
    InvalidTaskId, TaskOutsideTurn, AmbiguousTaskId, TaskNotFoundOrNotYours, TaskNotFound, TaskNotYours,
    TaskEnded, TaskUnassigned, CompletionRequiresGate, TaskCannotHardDelete, TaskCommentDenied
}

public sealed class HubException(HubError code) : Exception(code.ToString())
{
    public HubError Code { get; } = code;
    public IReadOnlyList<string>? TurnPeerIds { get; init; }
    public IReadOnlyList<string>? DisplayKeyCandidates { get; init; }
    public int? RemainingMessageBudget { get; init; }
    public int? RemainingHopBudget { get; init; }
}
