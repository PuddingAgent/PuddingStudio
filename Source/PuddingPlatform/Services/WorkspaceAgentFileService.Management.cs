using PuddingCode.Configuration;
using PuddingCode.Tasks;
using PuddingCode.Runtime;
using PuddingMcpHub;

namespace PuddingPlatform.Services;

internal sealed record AgentManagementPatch(string? DisplayName = null, string? Description = null,
    string? ProviderId = null, string? ModelId = null, bool? AllowManage = null,
    bool? Enabled = null, bool? Frozen = null);

public sealed partial class WorkspaceAgentFileService
{
    // Keep the revision and public fields from the same manifest under the writer lock.
    internal async Task<ResidentAgent[]> ResidentViewsAsync(CrewPrincipal who, string? target, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            var sources = Installations(who);
            if (target != null)
            {
                var agent = await CrewManifestAsync(who.WorkspaceId, target, ct);
                if (agent == null || !Identity(agent, target).IsResident || AgentAction.IsSensitive(target))
                    throw new CrewException(CrewError.Forbidden);
                return [ResidentView(who, agent, sources)];
            }
            return (await CrewDirectoryAsync(who.WorkspaceId, ct))
                .Where(a => Identity(a, a.AgentInstanceId).IsResident && !(a.IsFrozen && !a.IsEnabled)
                    && !AgentAction.IsSensitive(a.AgentInstanceId))
                .OrderBy(a => a.AgentInstanceId, StringComparer.Ordinal)
                .Select(a => ResidentView(who, a, sources)).ToArray();
        }
        finally { _writeLock.Release(); }
    }

    private ResidentAgent ResidentView(CrewPrincipal who, AgentInstanceManifest a, IReadOnlyList<CliInstallationOption> sources)
    {
        static string? Public(string? value) => AgentAction.IsSensitive(value) ||
            value?.Contains('\\') == true || value?.Contains(":/") == true || value?.StartsWith('/') == true ? null : value;
        var driver = ManagedInstallation(who, a, sources)?.Driver;
        var cli = a.CliBinding != null || driver != null;
        var id = a.AgentInstanceId;
        var grant = a.Capabilities?.AllowTools == true &&
            a.Capabilities.AllowedToolIds?.Contains(IAgentManagementGrantChecker.Agents, StringComparer.OrdinalIgnoreCase) == true;
        // File ticks exceed the exact integer range of JavaScript numbers.
        var revision = File.GetLastWriteTimeUtc(Path.Combine(_paths.AgentInstanceRoot(id), "manifest.json")).Ticks;
        return new(id, Public(a.DisplayName) ?? id, Public(a.Description), Public(a.TemplateId),
            Public(cli ? driver : a.PreferredProviderId), Public(cli ? a.CliModelId : a.PreferredModelId),
            cli, grant, a.IsEnabled, a.IsFrozen, revision.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private static CliInstallationOption? ManagedInstallation(CrewPrincipal who, AgentInstanceManifest current,
        IReadOnlyList<CliInstallationOption> sources) =>
        current.CliBinding is { } binding
            ? sources.FirstOrDefault(i => binding.ActorId == who.ActorId && i.InstallationId == binding.InstallationId)
            : sources.FirstOrDefault(i => i.AgentId == current.AgentInstanceId);

    private CliInstallationOption? RequireManagedTarget(CrewPrincipal who, AgentInstanceManifest current, bool residentOnly)
    {
        var id = current.AgentInstanceId;
        if (_draining.ContainsKey(id) || string.Equals(who.ActorId, id, StringComparison.OrdinalIgnoreCase) ||
            residentOnly && (!Identity(current, id).IsResident || current.IsFrozen ||
                string.Equals(who.AgentId, id, StringComparison.OrdinalIgnoreCase)))
            throw new CrewException(CrewError.Forbidden);

        var cli = ManagedInstallation(who, current, Installations(who));
        if (current.CliBinding != null && cli == null) throw new CrewException(CrewError.Forbidden);
        return cli;
    }

    // Profile edits and lifecycle switches must not replace prompts, channels, local grants or unrelated settings.
    internal async Task<AgentInstanceManifest> PatchManagedAgentAsync(CrewPrincipal who, string id,
        AgentManagementPatch patch, CancellationToken ct, bool residentOnly = false)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            var current = await CrewManifestAsync(who.WorkspaceId, id, ct)
                ?? throw new CrewException(CrewError.Forbidden);
            var resident = Identity(current, id).IsResident;
            if (!resident && (current is not { Lifecycle: "TaskBound", BoundTaskId.Length: > 0, ReclaimedAtUtc: null }
                    || patch.AllowManage == true))
                throw new CrewException(CrewError.Forbidden);

            var cli = RequireManagedTarget(who, current, residentOnly);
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
