using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PuddingCode.Configuration;
using PuddingWorkspaceIsolation.Contracts;

namespace PuddingPlatform.Services.Agents;

/// <summary>Only the host can issue these receipts. A path in a task claim is never a deletion capability.</summary>
public sealed class TaskCrewWorktrees(PuddingDataPaths paths, IWorkspaceIsolationManager isolation)
{
    private string Root(string ws, string id) => Path.Combine(paths.RuntimeRoot, "crew-work",
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ws + "\0" + id))));

    public async Task<WorkspaceIsolationLease> AcquireAsync(string ws, string id, WorkspaceIsolationAcquireRequest request,
        CancellationToken ct)
    {
        var root = Root(ws, id);
        var lease = await isolation.AcquireAsync(request with { PipelineStorageRoot = root }, ct);
        try
        {
            if (lease.EffectiveMode != WorkspaceIsolationMode.IsolatePerNode || lease.SharedFromLeaseId != null)
                throw new InvalidOperationException("施工队需要独立 Git 工作树。");
            await AtomicFileWriter.WriteJsonAsync(Path.Combine(root, lease.LeaseId + ".json"), lease, JsonSerializerOptions.Web, ct);
            return lease;
        }
        catch
        {
            await isolation.ReleaseAsync(lease, false, CancellationToken.None);
            throw;
        }
    }

    private static bool ValidReceipt(string root, string receipt, WorkspaceIsolationLease lease) =>
        lease is { EffectiveMode: WorkspaceIsolationMode.IsolatePerNode, SharedFromLeaseId: null }
        && lease.LeaseId == Path.GetFileNameWithoutExtension(receipt)
        && Path.GetFullPath(lease.WorkingDirectoryPath).StartsWith(
            Path.Combine(root, "worktrees") + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    internal async Task<List<WorkspaceIsolationLease>> ReadLeasesAsync(string ws, string id, CancellationToken ct)
    {
        var root = Root(ws, id);
        List<WorkspaceIsolationLease> result = [];
        if (!Directory.Exists(root)) return result;
        foreach (var receipt in Directory.EnumerateFiles(root, "iso_*.json"))
        {
            try
            {
                var lease = await AtomicFileWriter.ReadJsonAsync<WorkspaceIsolationLease>(receipt, JsonSerializerOptions.Web, ct);
                if (lease is { ReleasedAtUtc: null } && ValidReceipt(root, receipt, lease) &&
                    Directory.Exists(lease.WorkingDirectoryPath)) result.Add(lease);
            }
            catch (Exception ex) when (ex is IOException or JsonException or ArgumentException)
            {
                // A stale or invalid receipt is not evidence of a live checkout. Release remains strict.
            }
        }
        return result;
    }

    internal async Task<int> ReleaseAsync(string ws, string id, CancellationToken ct)
    {
        var root = Root(ws, id);
        if (!Directory.Exists(root)) return 0;
        var count = 0;
        foreach (var receipt in Directory.EnumerateFiles(root, "iso_*.json"))
        {
            var lease = await AtomicFileWriter.ReadJsonAsync<WorkspaceIsolationLease>(receipt, JsonSerializerOptions.Web, ct);
            if (lease == null || !ValidReceipt(root, receipt, lease))
                throw new InvalidDataException("Invalid crew lease.");
            await isolation.ReleaseAsync(lease with { RequireCleanWorktree = true }, false, ct);
            if (Directory.Exists(lease.WorkingDirectoryPath)) throw new IOException("Worktree still in use.");
            File.Delete(receipt);
            count++;
        }
        return count;
    }
}
