namespace PuddingDesktop.Foundation;

using System.Diagnostics;

/// <summary>只为用户选取的本机文档、制成品库中的图片构造启动参数。调用方负责显示错误。</summary>
public static class ShellFileLaunch
{
    // 可预览的脚本不一定可以交给系统关联程序执行。
    private static readonly HashSet<string> DocumentExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".log", ".json", ".jsonl", ".csv", ".tsv", ".xml", ".yml", ".yaml",
        ".pdf", ".docx", ".xlsx", ".pptx", ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp",
        ".mp3", ".wav", ".mp4", ".webm",
    };

    public static ProcessStartInfo? OpenPickedFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !DocumentExtensions.Contains(Path.GetExtension(path))
            || !IsRegularLocalFile(path))
            return null;

        return new ProcessStartInfo(path) { UseShellExecute = true, Verb = "open" };
    }

    public static ProcessStartInfo? SelectCraft(PanelCraftStore store, PanelCraft craft)
    {
        if (!store.TryResolveImagePath(craft, out var path)
            || !PanelImageSource.IsSupportedExtension(Path.GetExtension(path))
            || !IsRegularLocalFile(path))
            return null;

        // Explorer 的 /select, 后面固定为单个带引号的文件路径，不经 shell 或 PATH 查找。
        return new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"))
        {
            Arguments = $"/select,\"{path}\"",
            UseShellExecute = false,
        };
    }

    private static bool IsRegularLocalFile(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.Any(char.IsControl) || path.Contains('"')
            || path.StartsWith(@"\\") || path.StartsWith("//") || path.AsSpan(2).Contains(':'))
            return false;

        try
        {
            if (Path.GetFullPath(path) != path ||
                (OperatingSystem.IsWindows() && new DriveInfo(path[..3]).DriveType == DriveType.Network))
                return false;

            // 不跟随符号链接、目录联接或其他重解析点。
            var file = new FileInfo(path);
            if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0)
                return false;
            for (var directory = file.Directory; directory != null; directory = directory.Parent)
            {
                if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                    return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }
}
