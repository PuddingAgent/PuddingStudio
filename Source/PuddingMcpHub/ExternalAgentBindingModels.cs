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
