using System.Collections.Immutable;

namespace PuddingMcpServer.Contracts;

/// <summary>Hub permission groups granted to an external agent binding. Tool descriptors reference these names.</summary>
public static class McpPermissionGroups
{
    public const string Identity = "hub.identity";
    public const string PeerMessaging = "hub.peer_messaging";
    public const string TaskRead = "hub.task.read";
    public const string TaskComment = "hub.task.comment";
    public const string TaskManage = "hub.task.manage";
    public const string AgentManage = "hub.agent.manage";
    public const string MemorySearch = "hub.memory.search";

    public static ImmutableArray<string> All { get; } =
        [Identity, PeerMessaging, TaskRead, TaskComment, TaskManage, AgentManage, MemorySearch];
}
