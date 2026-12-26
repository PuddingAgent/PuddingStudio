namespace PuddingCode.Tasks;

/// <summary>AllowedAgentIds restricts directory visibility. IncludeTelemetry is a request, never a grant.</summary>
public sealed record FleetReadScope(string WorkspaceId, string CallerAgentId, string? ActorId,
    bool IncludeTelemetry, string? FocusTaskId = null, IReadOnlySet<string>? AllowedAgentIds = null);

public interface IFleetStatusReader
{
    Task<FleetStatusSnapshot> ReadWorkspaceAsync(FleetReadScope scope, CancellationToken ct = default);
}

public sealed record FleetStatusSnapshot(
    IReadOnlyList<FleetAgentStatus> Agents, FleetTelemetrySnapshot? Telemetry, DateTimeOffset ObservedAtUtc);

public sealed record FleetAgentStatus(
    string AgentId, string DisplayName, string Lifecycle, string Status,
    string? BoundTaskId, string? ActiveTaskId, string? Worktree, string? Branch,
    string[] WriteScopes, string? RoleTag, string Driver, string? ModelId,
    FleetQuotaHealth? QuotaHealth, FleetSpendSummary? TodaySpend)
{
    public string? ProviderId { get; init; }
    public bool Online { get; init; }
}

public sealed record FleetQuotaHealth(
    string State, string? Source, int? MinRemainingPercent, string? Balance,
    string? Currency, DateTimeOffset? QueriedAtUtc);

public sealed record FleetSpendSummary(
    decimal Amount, string Currency, long TotalTokens, long RequestCount,
    bool CostKnown, long UnknownCostRequests);

public sealed record FleetAgentsSummary(int Total, int Resident, int TaskBound, int Busy, int Idle);

public sealed record FleetTelemetrySnapshot(
    int ActiveConcurrency, int QueuedCount, int MaxConcurrency, string MaxConcurrencyScope,
    int PendingVerificationAndBlockedWip, int WipBackpressureThreshold, bool WipThrottled,
    FleetAgentsSummary AgentsSummary, FleetSpendSummary WorkspaceTodaySpend, FleetSpendSummary? FocusTaskSpend);
