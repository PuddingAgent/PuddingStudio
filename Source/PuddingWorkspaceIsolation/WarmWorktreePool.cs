using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PuddingWorkspaceIsolation.Contracts;
using static PuddingWorkspaceIsolation.WorkspaceIsolationManager;

namespace PuddingWorkspaceIsolation;

/// <summary>Only reuse clean, detached slots in the same workspace and repository.
/// Receipts live outside the checkout. Never reset an existing branch or discard edits.</summary>
public sealed class WarmWorktreePool(string root, int capacity = 4)
{
    private readonly string rootPath = Path.GetFullPath(root);
    public int Capacity { get; } = Math.Clamp(capacity, 1, 32);
    private sealed record Slot(string Repo, string Workspace, string Lease, bool Initializing);

    internal static bool Managed(WorkspaceIsolationLease lease) =>
        lease.LeaseId.StartsWith("iso_warm_", StringComparison.Ordinal);

    private string Group(string ws, string repo) => Path.Combine(rootPath,
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(ws + "\0" + repo)))[..24]);

    private static bool Safe(string path)
    {
        for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent)
            if (dir.LinkTarget != null) return false;
        return true;
    }

    private static Slot Read(string file)
    {
        if (new FileInfo(file).LinkTarget != null) throw new IOException("槽位记录不能使用链接。");
        return JsonSerializer.Deserialize<Slot>(File.ReadAllText(file)) ?? throw new IOException("槽位记录无效。");
    }

    private static void Save(string file, Slot slot)
    {
        var tmp = file + "." + Guid.NewGuid().ToString("N");
        File.WriteAllText(tmp, JsonSerializer.Serialize(slot));
        File.Move(tmp, file, true);
    }

    public bool Owns(WorkspaceIsolationLease lease)
    {
        var dir = Path.GetFullPath(lease.WorkingDirectoryPath);
        if (Path.GetDirectoryName(Path.GetDirectoryName(dir)) != rootPath ||
            !Safe(dir) || !File.Exists(dir + ".json")) return false;
        var slot = Read(dir + ".json");
        return !slot.Initializing && slot.Lease == lease.LeaseId && slot.Repo == lease.GitRepositoryRoot &&
            Group(slot.Workspace, slot.Repo) == Path.GetDirectoryName(dir);
    }

    internal async Task<string> RentAsync(string ws, string repo, string lease, string branch, string sha, CancellationToken ct)
    {
        var group = Group(ws, repo);
        if (!Safe(group)) throw new IOException("工作树池路径不能使用链接。");
        var admin = Path.Combine(repo, "Source", "PuddingPlatformAdmin");
        if (File.Exists(Path.Combine(admin, "pnpm-lock.yaml")))
            await CheckStoreAsync(admin, group, ct);
        using var guard = await LockAsync(repo, ct);
        Directory.CreateDirectory(group);
        for (int i = 1; i <= Capacity; i++)
        {
            var path = Path.Combine(group, $"slot-{i:D2}");
            var file = path + ".json";
            if (!Safe(path)) continue;
            var next = new Slot(repo, ws, lease, true);
            if (File.Exists(file))
            {
                var old = Read(file);
                if (old.Initializing || old.Lease != "" || old.Repo != repo || old.Workspace != ws ||
                    !await CleanAsync(path, repo, "", ct)) continue;
                await Git(path, ["checkout", "--no-overwrite-ignore", "-b", branch, sha], ct);
            }
            else
            {
                if (Directory.Exists(path) || File.Exists(path)) continue;
                Save(file, next);
                try { await CreateAsync(repo, path, branch, sha, ct); }
                catch
                {
                    // A failed precondition or already-cleaned add must not pin capacity for 30 minutes.
                    if (!Path.Exists(path)) File.Delete(file);
                    throw;
                }
            }
            Save(file, next with { Initializing = false });
            return path;
        }
        throw new IOException("工作树槽位已满，请先提交改动并归还已完成的工作树。");
    }

    internal async Task ReturnAsync(WorkspaceIsolationLease lease, CancellationToken ct)
    {
        if (!Owns(lease)) return; // Replayed release must never touch the next tenant.
        var repo = lease.GitRepositoryRoot!;
        using var guard = await LockAsync(repo, ct);
        if (!Owns(lease)) return;
        var path = lease.WorkingDirectoryPath;
        if (string.IsNullOrEmpty(lease.GitBranchName) || !await CleanAsync(path, repo, lease.GitBranchName, ct))
            throw new IOException("工作树有未提交改动、锁或分支变化，已保留现场。");
        await Git(path, ["checkout", "--detach", "HEAD"], ct);
        Save(path + ".json", Read(path + ".json") with { Lease = "" });
    }

    private static async Task<bool> CleanAsync(string path, string repo, string branch, CancellationToken ct)
    {
        if (!File.Exists(Path.Combine(path, ".git")) || new FileInfo(Path.Combine(path, ".git")).LinkTarget != null)
            return false;
        var admin = Path.GetFullPath(await Git(path, ["rev-parse", "--absolute-git-dir"], ct));
        var common = await Common(repo, ct);
        if (Path.GetDirectoryName(admin) != Path.Combine(common, "worktrees") || !Safe(admin) ||
            new[] { "locked", "MERGE_HEAD", "REBASE_HEAD", "CHERRY_PICK_HEAD", "REVERT_HEAD", "rebase-apply", "rebase-merge" }
                .Any(name => Path.Exists(Path.Combine(admin, name))) || Directory.EnumerateFiles(admin, "*.lock").Any() ||
            Path.GetFullPath(await Git(path, ["rev-parse", "--show-toplevel"], ct)) != path) return false;
        return await Git(path, ["branch", "--show-current"], ct) == branch &&
            await Git(path, ["status", "--porcelain", "--untracked-files=normal"], ct) == "";
    }

    private static async Task CheckStoreAsync(string admin, string group, CancellationToken ct)
    {
        var windows = OperatingSystem.IsWindows();
        var tool = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Concat(windows ? new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "pnpm")
            } : [])
            .Where(Path.IsPathFullyQualified).Select(dir => Path.Combine(dir, windows ? "pnpm.cmd" : "pnpm"))
            .FirstOrDefault(File.Exists) ?? throw new IOException("请安装 pnpm 并重启服务。");
        var info = new ProcessStartInfo(windows ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : tool)
        {
            UseShellExecute = false, WorkingDirectory = admin, RedirectStandardOutput = true, CreateNoWindow = true,
            Arguments = windows ? $"/d /s /c \"\"{tool}\" store path\"" : "store path"
        };
        using var process = Process.Start(info) ?? throw new IOException("无法检查 pnpm 仓库。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        try { await process.WaitForExitAsync(timeout.Token); }
        catch { if (!process.HasExited) process.Kill(true); throw; }
        var store = (await output).Trim();
        if (process.ExitCode != 0 || !Path.IsPathFullyQualified(store) ||
            !string.Equals(Path.GetPathRoot(store), Path.GetPathRoot(group), StringComparison.OrdinalIgnoreCase))
            throw new IOException("请将 pnpm 仓库和工作树池放在同一磁盘后重试。");
    }

    private static async Task<string> Git(string cwd, string[] args, CancellationToken ct)
    {
        var result = await RunGitAsync(cwd, args, ct);
        if (result.ExitCode != 0) throw new IOException(result.StdErr.Trim());
        return result.StdOut.Trim();
    }

    private static async Task<string> Common(string repo, CancellationToken ct) =>
        Path.GetFullPath(await Git(repo, ["rev-parse", "--path-format=absolute", "--git-common-dir"], ct));

    private static async Task<FileStream> LockAsync(string repo, CancellationToken ct)
    {
        var file = Path.Combine(await Common(repo, ct), "pudding-lifecycle.lock");
        for (int i = 0; ; i++)
        {
            ct.ThrowIfCancellationRequested();
            try { return new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose); }
            catch (IOException) when (i < 1800 && File.Exists(file)) { await Task.Delay(100, ct); }
        }
    }

    internal static async Task CreateAsync(string repo, string path, string branch, string sha, CancellationToken ct)
    {
        if (Directory.Exists(path)) throw new IOException("工作树路径已被占用。");
        try { await Git(repo, ["worktree", "add", "-b", branch, path, sha], ct); }
        catch
        {
            try { await HealAsync(repo, path, TimeSpan.Zero, CancellationToken.None); }
            catch (Exception e) when (e is IOException or OperationCanceledException or UnauthorizedAccessException) { }
            throw;
        }
    }

    // Match the exact linked checkout, never a human lock or a repository-wide prune.
    private static async Task<bool> HealAsync(string repo, string path, TimeSpan age, CancellationToken ct, bool preview = false)
    {
        var admins = Path.Combine(await Common(repo, ct), "worktrees");
        if (!Directory.Exists(admins) || !Safe(path)) return false;
        foreach (var admin in Directory.EnumerateDirectories(admins))
        {
            var locked = Path.Combine(admin, "locked");
            var link = Path.Combine(admin, "gitdir");
            if (!Safe(admin) || !File.Exists(locked) || !File.Exists(link) ||
                File.ReadAllText(locked).Trim() != "initializing" ||
                DateTime.UtcNow - File.GetLastWriteTimeUtc(locked) < age ||
                Path.GetFullPath(File.ReadAllText(link).Trim(), admin) != Path.Combine(path, ".git")) continue;
            if (preview) return true;
            await Git(repo, ["worktree", "unlock", path], ct);
            await RunGitAsync(repo, ["worktree", "remove", path], ct);
            return true;
        }
        return false;
    }

    public async Task<(int Total, int Busy, int Stale)> InspectAsync(bool repair, CancellationToken ct)
    {
        int total = 0, busy = 0, stale = 0;
        if (!Directory.Exists(rootPath) || !Safe(rootPath)) return (0, 0, 0);
        foreach (var group in Directory.EnumerateDirectories(rootPath).Where(Safe))
        {
            total += Capacity;
            foreach (var file in Directory.EnumerateFiles(group, "slot-*.json"))
            {
                ct.ThrowIfCancellationRequested();
                var slot = Read(file);
                if (Group(slot.Workspace, slot.Repo) != group || slot.Lease.Length == 0) continue;
                busy++;
                if (!slot.Initializing || DateTime.UtcNow - File.GetLastWriteTimeUtc(file) < TimeSpan.FromMinutes(30)) continue;
                if (!Directory.Exists(slot.Repo)) continue;
                var path = Path.ChangeExtension(file, null);
                using var guard = repair ? await LockAsync(slot.Repo, ct) : null;
                if (!File.Exists(file) || Read(file) != slot) continue;
                if (await HealAsync(slot.Repo, path, TimeSpan.FromMinutes(30), ct, preview: !repair)) stale++;
                if (repair && !Path.Exists(path)) File.Delete(file);
            }
        }
        return (total, busy, stale);
    }
}
