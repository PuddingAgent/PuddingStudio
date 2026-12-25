using PuddingCode.Configuration;
using PuddingCode.Tasks;

namespace PuddingPlatform.Services;

internal sealed record AgentManagementPatch(string? DisplayName = null, string? Description = null,
    string? ProviderId = null, string? ModelId = null, bool? AllowManage = null,
    bool? Enabled = null, bool? Frozen = null);

public sealed partial class WorkspaceAgentFileService
{
    // Profile edits and lifecycle switches must not replace prompts, channels, local grants or unrelated settings.
    internal async Task<AgentInstanceManifest> PatchManagedAgentAsync(CrewPrincipal who, string id,
        AgentManagementPatch patch, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            var current = await CrewManifestAsync(who.WorkspaceId, id, ct)
                ?? throw new CrewException(CrewError.Forbidden);
            var resident = Identity(current, id).IsResident;
            if (!resident && (current is not { Lifecycle: "TaskBound", BoundTaskId.Length: > 0, ReclaimedAtUtc: null }
                    || patch.AllowManage == true) || _draining.ContainsKey(id) ||
                string.Equals(who.ActorId, id, StringComparison.OrdinalIgnoreCase))
                throw new CrewException(CrewError.Forbidden);

            var installations = Installations(who);
            var cli = current.CliBinding is { } binding
                ? installations.FirstOrDefault(i => binding.ActorId == who.ActorId && i.InstallationId == binding.InstallationId)
                    ?? throw new CrewException(CrewError.Forbidden)
                : installations.FirstOrDefault(i => i.AgentId == id);
            if (cli != null && patch.ProviderId != null && patch.ProviderId != cli.Driver)
                throw new CrewException(CrewError.InvalidRequest);

            var updated = current with
            {
                DisplayName = patch.DisplayName ?? current.DisplayName,
                Description = patch.Description ?? current.Description,
                IsEnabled = patch.Enabled ?? current.IsEnabled,
                IsFrozen = patch.Frozen ?? current.IsFrozen,
                PreferredProviderId = cli == null ? patch.ProviderId ?? current.PreferredProviderId : current.PreferredProviderId,
                PreferredModelId = cli == null ? patch.ModelId ?? current.PreferredModelId : current.PreferredModelId,
                CliModelId = cli != null ? patch.ModelId ?? current.CliModelId : current.CliModelId,
                Capabilities = resident && patch.AllowManage is { } grant
                    ? WithManagementGrant(current.Capabilities, grant) : current.Capabilities
            };
            if (resident && cli == null && (patch.ProviderId != null || patch.ModelId != null))
            {
                var path = _paths.AgentInstanceConfigFile(id, "llm.json");
                if (await AtomicFileWriter.ReadJsonAsync<AgentInstanceLlmConfig>(path, JsonOptions, ct) is { Conscious: { } model } mirror)
                    await AtomicFileWriter.WriteJsonAsync(path, mirror with
                    {
                        Conscious = model with { ProviderId = updated.PreferredProviderId, ModelId = updated.PreferredModelId }
                    }, JsonOptions, ct);
            }
            await AtomicFileWriter.WriteJsonAsync(Path.Combine(_paths.AgentInstanceRoot(id), "manifest.json"),
                updated, JsonOptions, ct);
            return updated;
        }
        finally { _writeLock.Release(); }
    }
}
