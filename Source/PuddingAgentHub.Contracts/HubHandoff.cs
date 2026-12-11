namespace PuddingAgentHub.Contracts;

// Payloads for later scheduling and evidence validation at the workspace boundary.
public enum HubHandoffStatus { Completed, Blocked, NeedsReview, Failed }
public sealed record HubArtifact(string Kind, string? Ref = null, string? Path = null);
public sealed record HubVerification(string Command, string Result, string? Evidence);
public sealed record HubBlocker(string Reason, string Needs);
public sealed record HubNext(string SuggestedRole, string Note);
public sealed record HubHandoff(string Schema, HubHandoffStatus Status, string Summary,
    IReadOnlyList<HubArtifact> Artifacts, IReadOnlyList<HubVerification> Verification,
    IReadOnlyList<HubBlocker> Blockers, HubNext? Next);
public enum HubAskMode { Interactive, Suspend }
public sealed record HubAsk(string Id, string TurnId, HubPrincipal From, string To, string Question,
    IReadOnlyList<string> Options, HubAskMode Mode, string RootCauseId, string CausationId);
