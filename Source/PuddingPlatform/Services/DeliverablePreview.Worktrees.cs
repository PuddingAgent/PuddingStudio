namespace PuddingPlatform.Services;

internal static partial class DeliverablePathResolver
{
    // 只从项目自身的 Git 登记表取根。既不扫描请求路径的父目录，也不授权整个兄弟目录。
    private static string? RegisteredWorktree(
        string project, string unified, WorkspacePathValidator validator, CancellationToken ct)
    {
        const string markerSuffix = "/.git";
        var registry = Path.Combine(project, ".git", "worktrees");
        if (validator.IsForbiddenPath(registry) ||
            !DocumentPreviewPathPolicy.IsRegularPath(registry, directory: true, out _))
            return null;

        foreach (var entry in Directory.EnumerateDirectories(registry))
        {
            ct.ThrowIfCancellationRequested();
            var marker = ReadGitPointer(Path.Combine(entry, "gitdir"), validator);
            if (marker is null || !marker.EndsWith(markerSuffix, PathComparison) ||
                marker.StartsWith("//", StringComparison.Ordinal) || !Path.IsPathFullyQualified(marker))
                continue;

            var root = marker[..^markerSuffix.Length];
            if (root.Length == 0 || !UnderRoot(unified, root) ||
                !root.Equals(Path.GetFullPath(root).Replace('\\', '/'), PathComparison))
                continue;

            // 过期或伪造的登记记录不能把普通目录变成允许根。
            var check = validator.ValidateForBrowse(root, allowDriveRoot: false);
            if (!check.IsValid || check.NormalizedPath is not { } normalized ||
                !UnderRoot(unified, normalized)) continue;
            var backlink = ReadGitPointer(Path.Combine(normalized, ".git"), validator);
            if (string.Equals(backlink, "gitdir: " + entry.Replace('\\', '/'), PathComparison))
                return normalized;
        }
        return null;
    }

    private static string? ReadGitPointer(string path, WorkspacePathValidator validator)
    {
        if (validator.IsForbiddenPath(path) ||
            !DocumentPreviewPathPolicy.IsRegularPath(path, directory: false, out _)) return null;
        try
        {
            using var stream = File.OpenRead(path);
            var length = stream.Length;
            if (length is <= 0 or > 4096 || !IsExpectedFile(stream.SafeFileHandle, path)) return null;
            var bytes = new byte[length];
            stream.ReadExactly(bytes);
            var line = Utf8.GetString(bytes).TrimEnd('\r', '\n');
            return line.Any(char.IsControl) ? null : line.Replace('\\', '/');
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }
}
