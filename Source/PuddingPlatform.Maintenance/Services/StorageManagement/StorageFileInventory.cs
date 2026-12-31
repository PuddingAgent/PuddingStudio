using System.Diagnostics;
using PuddingCode.Storage;

namespace PuddingPlatform.Services.StorageManagement;

internal static class StorageFileInventory
{
    private const int MaxCandidates = 5000;
    private static readonly Dictionary<string, string> Groups = new(StringComparer.OrdinalIgnoreCase)
    {
        ["databases"] = "数据库目录", ["workspaces"] = "工作区", ["browser"] = "浏览器",
        ["runtime"] = "运行时文件", ["output"] = "交付物",
        ["fulltext-index"] = "全文索引", ["logs"] = "运行日志", ["retention-archive"] = "历史归档",
        ["agents"] = "智能体", ["backups"] = "备份", ["other"] = "其他文件",
    };
    private static readonly Dictionary<string, string> RuntimeGroups = new(StringComparer.OrdinalIgnoreCase)
    {
        ["cli-session-bindings"] = "命令行会话", ["ptc"] = "代码执行环境",
        ["crew-work"] = "任务工作树", ["other"] = "其他运行时文件",
    };

    // 每片限制时间和条目数，遍历上限包括目录、链接及非候选项。异常保留已读部分并标记。
    private static async Task<bool> WalkAsync(IEnumerable<string> roots, int limit, Func<FileInfo, bool> visit,
        CancellationToken ct)
    {
        var partial = false;
        var slice = Stopwatch.StartNew();
        var visited = 0;
        var pending = new Stack<IEnumerator<FileSystemInfo>>();
        pending.Push(roots.Select(path => (FileSystemInfo)new DirectoryInfo(path)).GetEnumerator());
        try
        {
            while (pending.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                if (visited >= limit) return true;
                if ((visited > 0 && visited % 1000 == 0) || slice.ElapsedMilliseconds >= 75)
                {
                    await Task.Delay(15, ct);
                    slice.Restart();
                }
                FileSystemInfo entry;
                try
                {
                    if (!pending.Peek().MoveNext())
                    {
                        pending.Pop().Dispose();
                        continue;
                    }
                    entry = pending.Peek().Current;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    partial = true;
                    pending.Pop().Dispose();
                    continue;
                }
                visited++;
                try
                {
                    if (!entry.Exists || entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                    if (entry is DirectoryInfo directory)
                        pending.Push(directory.EnumerateFileSystemInfos().GetEnumerator());
                    else if (entry is FileInfo file && !visit(file))
                        return true;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { partial = true; }
            }
            return partial;
        }
        finally
        {
            while (pending.TryPop(out var iterator)) iterator.Dispose();
        }
    }

    // 随同一次扫描汇总直属子项，避免再次遍历磁盘。
    private sealed class DirectoryUsage
    {
        private readonly Dictionary<string, (long Bytes, long Files)> _children = new(StringComparer.OrdinalIgnoreCase);
        private long _bytes, _files;
        private bool _truncated;

        public void Add(string relative, long bytes)
        {
            _bytes += bytes;
            _files++;
            var separator = relative.IndexOf(Path.DirectorySeparatorChar);
            var name = separator < 0 ? relative : relative[..(separator + 1)];
            if (!_children.TryGetValue(name, out var entry) && _children.Count >= 4096)
            {
                _truncated = true;
                return;
            }
            _children[name] = (entry.Bytes + bytes, entry.Files + 1);
        }

        public StorageDirectoryUsageDto ToDto(string key) => new(key, Groups[key], _bytes, _files)
        {
            DetailsTruncated = _truncated,
            TopEntries = _children.OrderByDescending(entry => entry.Value.Bytes).Take(8)
                .Select(entry => new StorageDirectoryEntryDto(Path.TrimEndingDirectorySeparator(entry.Key),
                    Path.EndsInDirectorySeparator(entry.Key), entry.Value.Bytes, entry.Value.Files)).ToArray(),
        };
    }

    internal static async Task<StorageDiskUsageDto> MeasureAsync(string root, CancellationToken ct, int limit = 500_000)
    {
        var sizes = new Dictionary<string, DirectoryUsage>(StringComparer.OrdinalIgnoreCase);
        var runtime = new Dictionary<string, (long Bytes, long Files)>(StringComparer.OrdinalIgnoreCase);
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var partial = await WalkAsync([root], limit, file =>
        {
            var relative = Path.GetRelativePath(root, file.FullName);
            var separator = relative.IndexOf(Path.DirectorySeparatorChar);
            var key = separator > 0 ? relative[..separator].ToLowerInvariant() : "other";
            if (!Groups.ContainsKey(key)) key = "other";
            if (!sizes.TryGetValue(key, out var group)) sizes[key] = group = new DirectoryUsage();
            var bytes = file.Length;
            group.Add(key == "other" ? relative : relative[(separator + 1)..], bytes);
            if (key == "runtime")
            {
                var next = relative.IndexOf(Path.DirectorySeparatorChar, separator + 1);
                var name = next < 0 ? "other" : relative[(separator + 1)..next].ToLowerInvariant();
                if (!RuntimeGroups.ContainsKey(name)) name = "other";
                var child = runtime.GetValueOrDefault(name);
                runtime[name] = (child.Bytes + bytes, child.Files + 1);
            }
            return true;
        }, ct);
        long? available = null;
        try { available = new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        var children = runtime.Select(kv => new StorageDirectoryUsageDto(kv.Key, RuntimeGroups[kv.Key], kv.Value.Bytes, kv.Value.Files))
            .OrderByDescending(item => item.Bytes).ToArray();
        return new(sizes.Select(kv => kv.Value.ToDto(kv.Key) with
            {
                Children = kv.Key == "runtime" ? children : null,
            })
            .OrderByDescending(item => item.Bytes).ToArray(), available, partial, DateTimeOffset.UtcNow);
    }

    // 根的每个祖先也必须安全，防止 logs 或任一浏览器目录本身是目录联接。
    internal static bool SafePath(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        if (Path.IsPathRooted(relative) || relative.Split(Path.DirectorySeparatorChar).Contains("..")) return false;
        var current = root;
        foreach (var part in relative.Split(Path.DirectorySeparatorChar).Prepend("."))
        {
            current = Path.Combine(current, part);
            if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint)) return false;
        }
        return true;
    }

    private static bool Allowed(string root, FileInfo file, StorageDataClassCatalog.StorageDataClassDefinition target)
    {
        var relative = Path.GetRelativePath(root, file.FullName).Replace(Path.DirectorySeparatorChar, '/');
        var prefix = target.FileRoots.FirstOrDefault(dir => relative.StartsWith(dir + "/", StringComparison.Ordinal));
        if (prefix is null) return false;
        if (target.TargetId != StorageAdminTargetIds.BrowserCodeCache)
            return StorageInventorySampler.IsLogFileName(file.Name);
        // Chromium 单条缓存，不碰 index、块文件、站点存储或 profile。
        var name = file.Name;
        return relative.Length == prefix.Length + 1 + name.Length && name.Length == 18
            && name[16] == '_' && name[17] is '0' or '1' && name.Take(16).All(char.IsAsciiHexDigit);
    }

    internal static async Task<(List<StorageFileCandidate> Files, bool Partial)> PreviewAsync(
        string root, StorageDataClassCatalog.StorageDataClassDefinition target, DateTimeOffset cutoff, CancellationToken ct)
    {
        var roots = new List<string>();
        var partial = false;
        foreach (var folder in target.FileRoots)
        {
            var path = Path.Combine(root, folder);
            try
            {
                if (Directory.Exists(path) && SafePath(root, path)) roots.Add(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { partial = true; }
        }
        var files = new List<StorageFileCandidate>();
        partial |= await WalkAsync(roots, 50_000, file =>
        {
            if (file.LastWriteTimeUtc < cutoff.UtcDateTime && Allowed(root, file, target))
            {
                if (files.Count >= MaxCandidates) return false;
                files.Add(new(Path.GetRelativePath(root, file.FullName), file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc));
            }
            return true;
        }, ct);
        return (files, partial);
    }

    internal static bool TryDelete(string root, StorageDataClassCatalog.StorageDataClassDefinition target,
        StorageFileCandidate candidate, DateTimeOffset cutoff)
    {
        try
        {
            if (Path.IsPathRooted(candidate.RelativePath) || candidate.LastWriteUtc >= cutoff.UtcDateTime) return false;
            var file = new FileInfo(Path.Combine(root, candidate.RelativePath));
            if (!Allowed(root, file, target) || !SafePath(root, file.FullName)) return false;
            // 拒绝正在读写的文件；保持句柄至删除提交，避免验证后又被写入。
            using var handle = File.OpenHandle(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Delete);
            file.Refresh();
            if (!file.Exists || file.Length != candidate.Length || file.LastWriteTimeUtc != candidate.LastWriteUtc
                || file.CreationTimeUtc != candidate.CreatedUtc || !SafePath(root, file.FullName)) return false;
            file.Delete();
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }
}
