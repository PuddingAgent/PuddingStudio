using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace PuddingPlatform.Services.Tasks;

/// <summary>Read immutable Git objects, never stage, checkout or run hooks in the author's tree.</summary>
internal sealed class TaskGateGit(TaskGatePolicy policy, string? checkout = null)
{
    private Task<int> GitAsync(Stream output, CancellationToken ct, params string[] args) =>
        GateProcess.ExecuteAsync("git", checkout ?? policy.Worktree, output, ct,
            ["--no-optional-locks", "--no-replace-objects", "-c", "core.fsmonitor=false",
             "-c", "core.hooksPath=/dev/null", "-c", "core.autocrlf=false", .. args]);

    private async Task<string> ReadAsync(CancellationToken ct, params string[] args)
    {
        using var buffer = new MemoryStream();
        if (await GitAsync(buffer, ct, args) != 0) throw new GateIssue("git_snapshot_unavailable");
        return new UTF8Encoding(false, true).GetString(buffer.ToArray());
    }

    // Evidence uses only references from the workspace repository. No worktree supplied by the caller.
    internal async Task<string> TrunkAsync(CancellationToken ct)
    {
        foreach (var name in new[] { "refs/heads/main", "refs/heads/master" })
            if (await GitAsync(Stream.Null, ct, "show-ref", "--verify", "--quiet", name) == 0)
                return (await ReadAsync(ct, "rev-parse", "--verify", name + "^{commit}")).Trim();
        throw new GateIssue("trunk_missing");
    }

    internal async Task<string> SummaryAsync(string baseline, string branch, string head, long plannedAt, CancellationToken ct)
    {
        var reference = "refs/heads/" + branch;
        if (branch.Length is 0 or > 256 || !IsCommit(head) ||
            await GitAsync(Stream.Null, ct, "check-ref-format", reference) != 0 ||
            (await ReadAsync(ct, "rev-parse", "--verify", reference + "^{commit}")).Trim() != head ||
            await GitAsync(Stream.Null, ct, "merge-base", "--is-ancestor", baseline, head) != 0)
            throw new GateIssue("delivery_changed");
        // Ignore changes brought in from the trunk since planning, but reject a branch already
        // delivered before the initial test basis was recorded. Later revisions keep the original time.
        var trunk = await TrunkAsync(ct);
        var dates = await ReadAsync(ct, "log", "--format=%ct", "--no-show-signature", "--no-merges", trunk + ".." + head, "--");
        if (string.IsNullOrWhiteSpace(dates) || dates.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Any(s => !long.TryParse(s, out var stamp) || stamp < plannedAt))
            throw new GateIssue("basis_not_frozen");
        var diff = await ReadAsync(ct, "diff", "--no-ext-diff", "--no-textconv", "--stat=100,65,40", trunk + "..." + head, "--");
        if (string.IsNullOrWhiteSpace(diff)) throw new GateIssue("empty_delivery");
        return diff;
    }

    internal async Task VerifyMergeAsync(string head, string merge, CancellationToken ct)
    {
        if (!IsCommit(merge) || await GitAsync(Stream.Null, ct, "merge-base", "--is-ancestor", head, merge) != 0 ||
            await GitAsync(Stream.Null, ct, "merge-base", "--is-ancestor", merge, await TrunkAsync(ct)) != 0)
            throw new GateIssue("not_merged");
    }

    private static bool IsCommit(string value) => value.Length is 40 or 64 && value.All(char.IsAsciiHexDigit);

    internal async Task<string> HeadAsync(CancellationToken ct)
    {
        if (!string.IsNullOrEmpty((await ReadAsync(ct, "rev-parse", "--show-prefix")).Trim()))
            throw new GateIssue("worktree_not_root");
        var head = (await ReadAsync(ct, "rev-parse", "--verify", "HEAD^{commit}")).Trim();
        if ((await ReadAsync(ct, "status", "--porcelain=v1", "-z", "--untracked-files=all", "--ignore-submodules=none")).Length != 0)
            throw new GateIssue("dirty_worktree", true);
        return head;
    }

    internal async Task<TaskGateSnapshot> FreezeAsync(string title, string[] requirements, string? executionId, CancellationToken ct)
    {
        var head = await HeadAsync(ct);
        if (await GitAsync(Stream.Null, ct, "merge-base", "--is-ancestor", policy.BaseCommit, head) != 0)
            throw new GateIssue("base_mismatch", true);
        // No rename folding: both the deleted path and the added path must be in scope.
        var files = (await ReadAsync(ct, "diff", "--no-ext-diff", "--no-textconv", "--name-only", "--no-renames",
            "-z", policy.BaseCommit, head, "--")).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        if (files.Length == 0) throw new GateIssue("empty_delivery", true);
        var outside = files.Where(f => !TaskGateDefinition.SafePath(f) || !policy.Checks.Any(c => c.Matches(f))).ToArray();
        if (outside.Length > 0) throw new GateIssue("out_of_scope", true, GateJson.Serialize(outside));
        var diff = await ReadAsync(ct, "diff", "--no-ext-diff", "--no-textconv", "--full-index", "--binary",
            "--no-renames", policy.BaseCommit, head, "--");
        if (diff.Length is 0 or > 180000 || diff.Contains("GIT binary patch", StringComparison.Ordinal))
            throw new GateIssue("diff_not_reviewable");
        if (head != await HeadAsync(ct)) throw new GateIssue("delivery_changed", true);
        return new(title, requirements, head, files, diff, policy,
            policy.Checks.Where(c => files.Any(c.Matches)).Select(c => c.Id).ToArray(), executionId);
    }

    internal async Task ExportAsync(string commit, string directory, CancellationToken ct)
    {
        var tree = (await ReadAsync(ct, "ls-tree", "-rz", commit)).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var blobs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in tree)
        {
            var parts = item.Split('\t', 2);
            var header = parts[0].Split(' ');
            if (header[1] == "commit") continue; // gitlinks are never checked out or fetched
            if (header[0] is not ("100644" or "100755") || !TaskGateDefinition.SafePath(parts[1]))
                throw new GateIssue("unsafe_git_entry");
            blobs.Add(parts[1], header[2]);
        }

        var archive = directory + ".zip";
        try
        {
            await using var stream = new FileStream(archive, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            if (await GitAsync(stream, ct, "archive", "--format=zip", commit) != 0) throw new IOException();
            stream.Position = 0;
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
            foreach (var entry in zip.Entries)
            {
                if (entry.FullName.EndsWith('/')) continue;
                if (!blobs.Remove(entry.FullName, out var oid)) throw new GateIssue("invalid_export");
                var file = Path.Combine(directory, entry.FullName);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                await using var input = entry.Open();
                await using var dest = new FileStream(file, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
                await input.CopyToAsync(dest, ct);
                // Match the Git blob ID, including the object header. Detect export-subst and export-ignore.
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
                hash.AppendData(Encoding.ASCII.GetBytes($"blob {dest.Length}\0"));
                dest.Position = 0;
                var buffer = new byte[8192];
                int read;
                while ((read = await dest.ReadAsync(buffer, ct)) > 0) hash.AppendData(buffer, 0, read);
                if (Convert.ToHexStringLower(hash.GetHashAndReset()) != oid) throw new GateIssue("invalid_export");
            }
            if (blobs.Count != 0) throw new GateIssue("incomplete_export");
        }
        finally { File.Delete(archive); }
    }
}

internal static class GateProcess
{
    internal static async Task<int> ExecuteAsync(string file, string cwd, Stream output, CancellationToken ct, params string[] args)
    {
        var info = new ProcessStartInfo(file)
        {
            WorkingDirectory = cwd, CreateNoWindow = true, UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        foreach (var key in info.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
            info.Environment.Remove(key);
        info.Environment["GIT_TERMINAL_PROMPT"] = "0";
        using var process = Process.Start(info) ?? throw new IOException();
        process.StandardInput.Close();
        try
        {
            await Task.WhenAll(process.StandardOutput.BaseStream.CopyToAsync(output, ct),
                process.StandardError.BaseStream.CopyToAsync(Stream.Null, ct), process.WaitForExitAsync(ct));
            return process.ExitCode;
        }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
    }
}
