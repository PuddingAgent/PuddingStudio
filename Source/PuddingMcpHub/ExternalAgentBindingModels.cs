using System.Collections.Immutable;
using PuddingMcpServer.Contracts;

namespace PuddingMcpHub;

// External callers have no trusted turn boundary. Share a rolling minute across all their sessions.
public sealed record ExternalAgentBudgetPolicy(int MessageBudget = 16, int HopBudget = 2);

public sealed record ExternalAgentBinding(
    string AgentId, string WorkspaceId, string ActorId, string DisplayName, bool Enabled,
    ImmutableHashSet<string> AllowedHubPermissions, ImmutableHashSet<string> AllowedToolPacks,
    ExternalAgentBudgetPolicy BudgetPolicy, bool TokenActive, DateTimeOffset CreatedAt,
    DateTimeOffset? TokenIssuedAt, DateTimeOffset? TokenRevokedAt)
{
    public static ImmutableHashSet<string> Defaults { get; } =
        [McpPermissionGroups.Identity, McpPermissionGroups.PeerMessaging,
         McpPermissionGroups.TaskRead, McpPermissionGroups.TaskComment];
}

public sealed record BindingSettings(string? DisplayName = null, string[]? AllowedHubPermissions = null,
    ExternalAgentBudgetPolicy? BudgetPolicy = null, bool? Enabled = null);

public sealed record BindingIssue(ExternalAgentBinding Binding, string TokenOnce)
{
    public override string ToString() => Binding.AgentId;
}

public interface ILocalHubAddress
{
    Uri? BaseAddress { get; }
}

/// <summary>
/// Snapshot of the local MCP listener endpoint. <see cref="Port"/> is the configured (requested) port,
/// <see cref="ActivePort"/> is the port actually bound right now (null when not listening).
/// </summary>
public sealed record LocalHubEndpointSettings(int Port, int DefaultPort, int? ActivePort, bool Listening, string? Url,
    bool PortFromConfigFile)
{
    public bool Enabled { get; init; } = true;
}

/// <summary>Read and change the fixed loopback port of the local MCP listener.</summary>
public interface ILocalHubSettings
{
    LocalHubEndpointSettings Read();

    /// <summary>Rebind the listener on <paramref name="port"/> and persist it to system.json. Throws on conflict.</summary>
    Task<LocalHubEndpointSettings> UpdatePortAsync(int port, CancellationToken ct);
}
