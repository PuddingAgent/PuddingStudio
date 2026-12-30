using PuddingAgentHub.Contracts;

namespace PuddingMcpHub;

public sealed record HubDirectory(string WorkspaceName, string Path, IReadOnlyList<HubPeer> Peers,
    IReadOnlyDictionary<string, string>? Status = null);
public sealed record HubDispatch(string MessageId, string OperationId, string To, string Text, string? TaskId);
public sealed record HubAudit(HubEvent Event, string Tool, string OperationId, string? Target,
    string Status, long DurationMs);

public interface IExternalHubBackend
{
    // Revalidate workspace membership and resolve contacts under the bound actor on every request.
    Task<HubDirectory> DirectoryAsync(ExternalAgentBinding binding, CancellationToken ct);
    Task<bool> AlreadySentAsync(ExternalAgentBinding binding, HubDispatch message, CancellationToken ct);
    Task DispatchAsync(ExternalAgentBinding binding, HubDispatch message, CancellationToken ct);
    Task<object> ExecuteAsync(ExternalAgentBinding binding, HubAction request, CancellationToken ct);
    Task AuditAsync(HubAudit audit, CancellationToken ct);
}

public abstract record HubAction;
public sealed record ListCards(string? Status = null, bool AssignedToMe = false, int Limit = 50) : HubAction;
public sealed record GetCard(string TaskId) : HubAction;
public sealed record Comment(string TaskId, string Text, string OperationId) : HubAction;
public sealed record SubmitHandoff(string TaskId, HubHandoff Handoff, string? OperationId = null) : HubAction;
public sealed record CreateCard(string Title, string Type = "task", string Priority = "p3",
    string? Description = null, string? AssigneeAgentId = null, string? AcceptanceCriteria = null) : HubAction;
public sealed record CardPatch(string? Title = null, string? Priority = null, string? Status = null,
    string? Description = null, string[]? Tags = null, DateTimeOffset? DueAtUtc = null);
public sealed record UpdateCard(string TaskId, CardPatch Patch, int? ExpectedVersion = null) : HubAction;
public sealed record AssignCard(string TaskId, string AssigneeAgentId, int? ExpectedVersion = null) : HubAction;
public sealed record LaunchCard(string TaskId, int? ExpectedVersion = null) : HubAction;
public sealed record SearchMemory(string Query, int Limit = 10) : HubAction
{
    // Bound each chapter in the SQL projection and again on the wire (SQLite counts Unicode code points).
    public const int MaxContentLength = 2048;
}
