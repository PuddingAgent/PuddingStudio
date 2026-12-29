using System.Text.Json;
using PuddingCode.Configuration;
using PuddingCode.Tasks;
using PuddingPlatform.Data.Dtos;

namespace PuddingPlatform.Services;

/// <summary>
/// PA-02 I2 archive through the existing manifest authority: archive is a terminal flag on the same manifest (no second
/// store), fenced by the directory revision. It does not start or stop any execution.
/// </summary>
public sealed partial class WorkspaceAgentFileService
{
    public async Task<WorkspaceAgentDto> ArchiveAgentAsync(string workspaceId, string agentId, long expectedRevision,
        CancellationToken ct = default)
    {
        await ArchiveCoreAsync(workspaceId, agentId, expectedRevision, null, ct).ConfigureAwait(false);
        return await GetAgentAsync(workspaceId, agentId, ct).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Agent instance '{agentId}' 不存在");
    }

    internal Task ArchiveResidentAsync(CrewPrincipal who, string agentId, long? expectedRevision, CancellationToken ct) =>
        ArchiveCoreAsync(who.WorkspaceId, agentId, expectedRevision, who, ct);

    private async Task ArchiveCoreAsync(string workspaceId, string agentId, long? expectedRevision,
        CrewPrincipal? manager, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(workspaceId) || agentId.Length > 128 || string.IsNullOrWhiteSpace(agentId)
            || expectedRevision < 0)
            throw new ArgumentException("A bounded agent archive request is required.");
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var manifestPath = Path.Combine(ResolveAgentInstanceRoot(agentId), "manifest.json");
            // With no caller revision, fence the read itself inside the same write lock.
            expectedRevision ??= File.GetLastWriteTimeUtc(manifestPath).Ticks;
            var manifest = (manager == null
                ? await LoadInstanceManifestAsync(agentId, ct).ConfigureAwait(false)
                : await CrewManifestAsync(workspaceId, agentId, ct).ConfigureAwait(false))
                ?? throw new KeyNotFoundException($"Agent instance '{agentId}' 不存在");
            if (manager != null) RequireManagedTarget(manager, manifest, residentOnly: true);
            if (!string.Equals(manifest.WorkspaceId, workspaceId, StringComparison.Ordinal))
                throw new UnauthorizedAccessException("The agent belongs to another workspace.");
            var currentRevision = File.GetLastWriteTimeUtc(manifestPath).Ticks;
            if (expectedRevision != currentRevision)
                throw new InvalidOperationException("The agent revision changed.");
            if (manifest.IsFrozen) throw new InvalidOperationException("The agent is already archived.");
            var updated = manifest with
            {
                IsEnabled = false,
                IsFrozen = true,
            };
            ct.ThrowIfCancellationRequested();
            await AtomicFileWriter.WriteJsonAsync(
                manifestPath, updated,
                System.Text.Json.JsonSerializerOptions.Web, ct).ConfigureAwait(false);
            _nodes?.Release(workspaceId, agentId);
        }
        finally { _writeLock.Release(); }
    }
}
