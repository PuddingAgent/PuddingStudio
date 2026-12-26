namespace PuddingCode.Configuration;

public sealed record ModelPoolMember
{
    public required string MemberId { get; init; }
    public required string SourceKind { get; init; }
    public required string ProviderId { get; init; }
    public required string ModelId { get; init; }
    public int Priority { get; init; } = 1;
    public int Weight { get; init; } = 1;
    public int MaxConcurrent { get; init; } = 1;
    public bool Enabled { get; init; } = true;
    public ModelParameters? Parameters { get; init; }
}

public sealed record ModelPool
{
    public required string PoolId { get; init; }
    public string Scope { get; init; } = "global";
    public required string Name { get; init; }
    public string? Description { get; init; }
    public bool IsSystem { get; init; }
    public bool IsEnabled { get; init; } = true;
    public bool AllowCodeWrite { get; init; }
    public string RoutingStrategy { get; init; } = "priority_overflow";
    public string AgentAcquisitionMode { get; init; } = "reuse_then_spawn";
    public int MaxConcurrent { get; init; } = 4;
    public string[] ExcludedModelPatterns { get; init; } = [];
    public ModelPoolMember[] Members { get; init; } = [];

    // Workspace row metadata. Inherited/global definitions carry version 0.
    public long Version { get; init; }
    public DateTimeOffset? UpdatedAtUtc { get; init; }
}

public sealed record ModelPoolsConfig(List<ModelPool> Pools);

/// <summary>Per-member ceiling before accounting for live usage across pools and providers.</summary>
public sealed record ModelPoolCandidate(ModelPoolMember Member, UnifiedModel Model,
    int MaxConcurrent, ModelParameters Parameters);

public sealed record ResolvedModelPool(ModelPool Pool, IReadOnlyList<ModelPoolCandidate> Candidates);

public interface IModelPoolResolver
{
    Task<IReadOnlyList<ModelPool>> ListAsync(string workspaceId, CancellationToken ct = default);
    Task<ResolvedModelPool?> ResolveAsync(string workspaceId, string poolId, CancellationToken ct = default);
}
