using PuddingCode.Configuration;

namespace PuddingCode.Tasks;

/// <summary>Reads the current workspace reference and manifest on every invocation, including mid-turn.</summary>
public interface IAgentManagementGrantChecker
{
    const string Agents = "cap-manage-agents";
    const string Tasks = "cap-manage-tasks";

    Task<AgentInstanceManifest?> ReadCallerAsync(string workspace, string id, CancellationToken ct);

    static bool IsToolEnabledResident(AgentInstanceManifest? caller) =>
        caller is { Lifecycle: null or "Resident", BoundTaskId: null, ReclaimedAtUtc: null,
            IsEnabled: true, IsFrozen: false, Capabilities: { AllowTools: true, AllowedToolIds: not null } };

    static bool Allows(AgentInstanceManifest? caller, string capability) =>
        IsToolEnabledResident(caller) &&
        (capability == Tasks || caller!.Capabilities.AllowedToolIds.Contains(capability, StringComparer.OrdinalIgnoreCase));

    // The management switch is for agent administration. Check the live workspace account separately.
    Task<bool> CanWriteWorkspaceAsync(string workspace, string actor, CancellationToken ct) => Task.FromResult(false);

    async Task<bool> CanUseTaskBoardAsync(string workspace, string id, string actor, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(actor)) return false;
        return await HasGrantAsync(workspace, id, Tasks, ct) &&
            await CanWriteWorkspaceAsync(workspace, actor, ct);
    }

    async Task<bool> HasGrantAsync(string workspace, string id, string capability, CancellationToken ct)
    {
        var caller = await ReadCallerAsync(workspace, id, ct);
        return caller != null && caller.WorkspaceId == workspace && caller.AgentInstanceId == id &&
            Allows(caller, capability);
    }
}
