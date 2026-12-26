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
    // Clients substitute the one-time secret in memory. No read endpoint can reconstruct it.
    public object DescribeConnection(Uri? root)
    {
        var url = root == null ? null : new Uri(root, "mcp").AbsoluteUri;
        var headers = new Dictionary<string, string> { ["Authorization"] = "Bearer {tokenOnce}" };
        return new
        {
            AgentId, WorkspaceId, DisplayName, AllowedHubPermissions, Enabled, TokenActive,
            listening = root != null, url, httpToolsUrl = root == null ? null : new Uri(root, "api/local-hub/v1/tools/").AbsoluteUri,
            mcpServers = new { pudding = new { type = "http", url, headers } },
            instructions = "先调用 hub_whoami 核对身份，再调用 hub_list_peers 查看同伴。仅向可信客户端提供密钥。"
        };
    }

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
    public string BindAddress { get; init; } = McpServerOptions.LoopbackBindAddress;
    public string? ActiveBindAddress { get; init; }
}

/// <summary>Read and change the local MCP listener. An omitted address preserves the current scope.</summary>
public interface ILocalHubSettings
{
    LocalHubEndpointSettings Read();

    Task<LocalHubEndpointSettings> UpdateEndpointAsync(int port, string? bindAddress, CancellationToken ct);
}
