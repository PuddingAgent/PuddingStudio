using System.Text.Json.Serialization;

namespace PuddingAgentRuntimeBridge;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(BridgeOrigin.UserChat), "UserChat")]
[JsonDerivedType(typeof(BridgeOrigin.AgentDelegation), "AgentDelegation")]
[JsonDerivedType(typeof(BridgeOrigin.TaskDiscussion), "TaskDiscussion")]
[JsonDerivedType(typeof(BridgeOrigin.TaskAssignment), "TaskAssignment")]
[JsonDerivedType(typeof(BridgeOrigin.WorkflowNode), "WorkflowNode")]
[JsonDerivedType(typeof(BridgeOrigin.EventTrigger), "EventTrigger")]
public abstract record BridgeOrigin
{
    private BridgeOrigin() { }
    public sealed record UserChat : BridgeOrigin;
    public sealed record AgentDelegation(string ParentOperationId) : BridgeOrigin;
    public sealed record TaskDiscussion(string CommentId) : BridgeOrigin;
    public sealed record TaskAssignment(string AssignmentId) : BridgeOrigin;
    public sealed record WorkflowNode(string WorkflowRunId, string NodeId) : BridgeOrigin;
    public sealed record EventTrigger(string EventId) : BridgeOrigin;

    internal void Validate()
    {
        switch (this)
        {
            case AgentDelegation delegation:
                ArgumentException.ThrowIfNullOrWhiteSpace(delegation.ParentOperationId);
                break;
            case TaskDiscussion discussion:
                ArgumentException.ThrowIfNullOrWhiteSpace(discussion.CommentId);
                break;
            case TaskAssignment assignment:
                ArgumentException.ThrowIfNullOrWhiteSpace(assignment.AssignmentId);
                break;
            case WorkflowNode node:
                ArgumentException.ThrowIfNullOrWhiteSpace(node.WorkflowRunId);
                ArgumentException.ThrowIfNullOrWhiteSpace(node.NodeId);
                break;
            case EventTrigger trigger:
                ArgumentException.ThrowIfNullOrWhiteSpace(trigger.EventId);
                break;
        }
    }
}

// ActorId is absent for legacy host-owned turns. Absence never grants approval authority.
public sealed record BridgeSession(string WorkspaceId, string AgentId, string? ActorId,
    string SessionId, string ProviderId, string BindingRevision);

public sealed record BridgeTurn(BridgeSession Session, string TurnId, string OperationId,
    string AttemptId, BridgeOrigin Origin, string? TaskId = null)
{
    public void Validate()
    {
        ArgumentNullException.ThrowIfNull(Session);
        ArgumentException.ThrowIfNullOrWhiteSpace(Session.WorkspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(Session.AgentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(Session.SessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(Session.ProviderId);
        ArgumentException.ThrowIfNullOrWhiteSpace(Session.BindingRevision);
        ArgumentException.ThrowIfNullOrWhiteSpace(TurnId);
        ArgumentException.ThrowIfNullOrWhiteSpace(OperationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(AttemptId);
        ArgumentNullException.ThrowIfNull(Origin);
        Origin.Validate();
        if (Origin is BridgeOrigin.TaskDiscussion or BridgeOrigin.TaskAssignment)
            ArgumentException.ThrowIfNullOrWhiteSpace(TaskId);
    }

    /// <summary>The receiver comes from the authenticated acceptance/lease owner, never the wire.</summary>
    public void DemandMatch(BridgeTurn requested)
    {
        Validate();
        if (this != requested)
            throw new UnauthorizedAccessException("The request does not match the accepted turn.");
    }
}

public sealed record BridgeContinuation(BridgeSession Session, string Handle)
{
    public void ValidateFor(BridgeSession target, BridgeCapabilities capabilities)
    {
        if (Session != target) throw new UnauthorizedAccessException("Continuation belongs to another binding.");
        if (!capabilities.HasFlag(BridgeCapabilities.Resume))
            throw new NotSupportedException("This provider supports single-turn execution only.");
        ArgumentException.ThrowIfNullOrWhiteSpace(Handle);
    }
}

public sealed record BridgeApproval(BridgeTurn Turn, string RequestId, string ToolCallId)
{
    /// <summary>actorId is supplied by the authenticated control endpoint.</summary>
    public void ValidateDecision(BridgeApproval requested, string actorId)
    {
        Turn.DemandMatch(requested.Turn);
        ArgumentException.ThrowIfNullOrWhiteSpace(actorId);
        ArgumentException.ThrowIfNullOrWhiteSpace(RequestId);
        ArgumentException.ThrowIfNullOrWhiteSpace(ToolCallId);
        if (this != requested || Turn.Session.ActorId != actorId)
            throw new UnauthorizedAccessException("Approval does not match the pending tool request.");
    }
}
