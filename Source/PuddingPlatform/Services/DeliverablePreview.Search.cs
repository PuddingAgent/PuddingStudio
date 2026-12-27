using PuddingCode.Configuration;

namespace PuddingPlatform.Services;

internal sealed record FileSearchMatch(string Path, DateTime UpdatedAtUtc);
internal sealed record FileSearchPage(List<FileSearchMatch> Items, bool Truncated);

internal static partial class DeliverablePreview
{
    private static readonly HashSet<string> SkipSearchDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", "bin", "obj", "dist", "temp", "TestResults"
    };

    // Match relative paths only. Never interpret the term as a path or glob.
    // Leave file reads to the existing preview endpoint and its handle check.
    internal static FileSearchPage? FindFiles(PuddingDataPaths paths, WorkspacePathValidator validator,
        string workspaceId, string? projectBasePath, string term, CancellationToken ct)
    {
        if (!ValidSegment(workspaceId) || string.IsNullOrWhiteSpace(term)) return null;
        var configured = !string.IsNullOrWhiteSpace(projectBasePath);
        var project = configured || workspaceId == "default"
            ? DocumentPreviewPathPolicy.ResolveWorkspaceRoot(projectBasePath, validator)
            : null;
        if (configured && project is null || project != null && validator.IsForbiddenPath(project)) return null;
        var root = project ?? paths.WorkspaceRoot(workspaceId);
        if (!DocumentPreviewPathPolicy.IsRegularPath(root, true, out _)) return null;

        var items = new List<FileSearchMatch>();
        var pending = new Queue<DirectoryInfo>();
        pending.Enqueue(new DirectoryInfo(root));
        var remaining = 25000;
        var incomplete = false;
        while (pending.TryDequeue(out var dir))
        {
            ct.ThrowIfCancellationRequested();
            if (!DocumentPreviewPathPolicy.IsRegularPath(dir.FullName, true, out _)) continue;
            try
            {
                foreach (var entry in dir.EnumerateFileSystemInfos())
                {
                    ct.ThrowIfCancellationRequested();
                    if (--remaining < 0) return new(items, true);
                    if (!ValidSegment(entry.Name) ||
                        (entry.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System)) != 0 ||
                        (project != null && validator.IsForbiddenPath(entry.FullName))) continue;
                    var path = Path.GetRelativePath(root, entry.FullName).Replace('\\', '/');
                    if (path.Length > WorkspacePathValidator.MaxPathLength) continue;
                    if (entry is DirectoryInfo child)
                    {
                        if (SkipSearchDirectories.Contains(entry.Name) ||
                            (project is null && path.Equals("agents", StringComparison.OrdinalIgnoreCase))) continue;
                        pending.Enqueue(child);
                        continue;
                    }
                    if (!path.Contains(term, StringComparison.OrdinalIgnoreCase)) continue;
                    var ext = entry.Extension.ToLowerInvariant();
                    if (Language(ext) is null && ext is not (".md" or ".markdown" or ".txt" or ".log" or
                        ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif")) continue;
                    if (!DocumentPreviewPathPolicy.IsRegularPath(entry.FullName, false, out _)) continue;
                    if (items.Count == 50) return new(items, true);
                    items.Add(new(path, entry.LastWriteTimeUtc));
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                if (dir.FullName == root) return null;
                incomplete = true;
            }
        }
        return new(items, incomplete);
    }
}
