using PuddingCode.Configuration;

namespace PuddingCode.Tasks;

/// <summary>Reads the current workspace reference and manifest on every invocation, including mid-turn.</summary>
public interface IAgentManagementGrantChecker
{
    const string Agents = "cap-manage-agents";
    const string Tasks = "cap-manage-tasks";

    Task<AgentInstanceManifest?> ReadCallerAsync(string workspace, string id, CancellationToken ct);

    static bool Allows(AgentInstanceManifest? caller, string capability) =>
        caller is { Lifecycle: null or "Resident", BoundTaskId: null, ReclaimedAtUtc: null,
            IsEnabled: true, IsFrozen: false, Capabilities.AllowTools: true } &&
        caller.Capabilities.AllowedToolIds?.Contains(capability, StringComparer.OrdinalIgnoreCase) == true;

    async Task<bool> HasGrantAsync(string workspace, string id, string capability, CancellationToken ct)
    {
        var caller = await ReadCallerAsync(workspace, id, ct);
        return caller != null && caller.WorkspaceId == workspace && caller.AgentInstanceId == id &&
            Allows(caller, capability);
    }
}
