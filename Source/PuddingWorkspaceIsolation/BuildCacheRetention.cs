namespace PuddingWorkspaceIsolation;

public sealed record CacheInventory(long BuildBytes, long RecoverableBytes, int Candidates, long SqliteBytes);

/// <summary>Only leaf build outputs are disposable. Never prune the build root, installed
/// products, arbitrary sibling directories, linked trees, or any part of a database.</summary>
public static class BuildCacheRetention
{
    private sealed record Entry(DirectoryInfo Folder, long Bytes, DateTime LastWrite, bool Protected);

    public static CacheInventory Inspect(string? repository, string databases, bool apply, CancellationToken ct,
        long quota = 6L << 30)
    {
        long sqlite = 0, total = 0, recoverable = 0;
        int count = 0;
        if (Directory.Exists(databases) && Safe(databases))
            sqlite = Files(databases).Where(f => IsDatabase(f.Name)).Sum(f => f.Length);
        if (string.IsNullOrEmpty(repository)) return new(0, 0, 0, sqlite);
        var root = Path.GetFullPath(Path.Combine(repository, "temp", "build"));
        if (!Directory.Exists(root) || !Safe(root)) return new(0, 0, 0, sqlite);

        var running = new List<string>();
        foreach (var process in System.Diagnostics.Process.GetProcesses())
        {
            using (process)
            {
                try { if (process.MainModule?.FileName is { } exe) running.Add(exe); }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
            }
        }
        var temp = new List<Entry>();
        var guardian = new List<Entry>();
        foreach (var dir in new DirectoryInfo(root).EnumerateDirectories())
        {
            ct.ThrowIfCancellationRequested();
            if (dir.LinkTarget != null) continue;
            if (dir.Name == "guardian")
            {
                foreach (var item in dir.EnumerateDirectories().Where(d => d.LinkTarget == null))
                {
                    var entry = Measure(item, ct);
                    total += entry.Bytes;
                    if (Guid.TryParseExact(item.Name, "N", out _)) guardian.Add(entry);
                }
            }
            else
            {
                var entry = Measure(dir, ct);
                total += entry.Bytes;
                // Recognize isolated dotnet --artifacts-path trees by layout.
                var children = dir.EnumerateFileSystemInfos().ToArray();
                if (children.Any(c => c.Name == "obj") && children.All(c => c is DirectoryInfo &&
                    c.Name is "bin" or "obj" or "publish" or "package" or "TestResults")) temp.Add(entry);
            }
        }

        var now = DateTime.UtcNow;
        var remaining = temp.Sum(t => t.Bytes);
        foreach (var e in guardian.OrderByDescending(t => t.Folder.LastWriteTimeUtc).Skip(2)
            .Concat(temp.OrderBy(t => t.LastWrite)))
        {
            ct.ThrowIfCancellationRequested();
            var age = now - e.LastWrite;
            var temporary = temp.Contains(e);
            if (running.Any(exe => exe.StartsWith(e.Folder.FullName + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) ||
                e.Protected || age < TimeSpan.FromHours(1) ||
                (temporary && age < TimeSpan.FromDays(7) && remaining <= quota)) continue;
            if (temporary) remaining -= e.Bytes;
            recoverable += e.Bytes;
            count++;
            if (!apply) continue;
            try
            {
                e.Folder.Refresh();
                if (!e.Folder.Exists || !Safe(e.Folder.FullName) || Measure(e.Folder, ct) != e) continue;
                e.Folder.Delete(recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return new(total, recoverable, count, sqlite);
    }

    private static bool IsDatabase(string name) =>
        name.EndsWith(".db", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".sqlite", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".sqlite3", StringComparison.OrdinalIgnoreCase) || name.EndsWith("-wal") || name.EndsWith("-shm");

    private static bool Safe(string path)
    {
        for (var d = new DirectoryInfo(path); d != null; d = d.Parent)
            if (d.LinkTarget != null) return false;
        return true;
    }

    private static IEnumerable<FileInfo> Files(string root) => new DirectoryInfo(root).EnumerateFiles("*",
        new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint });

    private static Entry Measure(DirectoryInfo dir, CancellationToken ct)
    {
        var latest = dir.LastWriteTimeUtc;
        long bytes = 0;
        bool protect = false;
        var stack = new Stack<DirectoryInfo>();
        stack.Push(dir);
        while (stack.TryPop(out var folder))
        foreach (var item in folder.EnumerateFileSystemInfos())
        {
            ct.ThrowIfCancellationRequested();
            if (item.Attributes.HasFlag(FileAttributes.ReparsePoint) || item.Name == ".git")
            {
                protect = true;
                continue;
            }
            if (item is DirectoryInfo child) stack.Push(child);
            if (item.LastWriteTimeUtc > latest) latest = item.LastWriteTimeUtc;
            if (item is not FileInfo file) continue;
            bytes += file.Length;
            if (IsDatabase(file.Name) || file.Name is ".git" or ".pudding-host.lock") protect = true;
        }
        return new(dir, bytes, latest, protect);
    }
}
