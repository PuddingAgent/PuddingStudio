using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using PuddingCode.Configuration;
using PuddingWorkspace.Contracts;

namespace PuddingPlatform.Services;

internal sealed record DeliverableError(string ErrorCode, string Message);
internal sealed record ResolvedDeliverableFile(FileStream Stream, string FullPath, string DisplayName,
    string NormalizedPath, long Length, DateTimeOffset LastWriteTimeUtc);
internal sealed record ResolvedDeliverableDirectory(string FullPath, string NormalizedPath);

/// <summary>Only this boundary may resolve a deliverable. Consumers read the verified handle directly.</summary>
internal static partial class DeliverablePathResolver
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly DeliverableError Invalid = new(DocumentPreviewErrorCodes.InvalidPath,
        "路径无效或超出当前工作区，请重新选择文件");
    private static readonly DeliverableError Unavailable = new(DocumentPreviewErrorCodes.RootUnavailable,
        "工作区目录不可用，请检查工作区设置");
    private static readonly DeliverableError Missing = new(DocumentPreviewErrorCodes.NotFound,
        "文件不存在或无法读取，请刷新文件列表");

    internal static async Task<(ResolvedDeliverableFile? File, DeliverableError? Error)> OpenFileAsync(
        PuddingDataPaths paths, WorkspacePathValidator validator, string workspaceId, string? projectBasePath,
        string? rawPath, CancellationToken ct, string? expectedRootId = null, Func<string?>? environmentReader = null)
    {
        var (path, error) = Resolve(paths, validator, workspaceId, projectBasePath, rawPath, ct,
            expectedRootId, environmentReader, directory: false);
        if (path is null) return (null, error);

        FileStream? stream = null;
        try
        {
            stream = new FileStream(path.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (!IsExpectedFile(stream.SafeFileHandle, path.FullPath)) return (null, Invalid);
            ct.ThrowIfCancellationRequested();
            var result = new ResolvedDeliverableFile(stream, path.FullPath, Path.GetFileName(path.FullPath),
                path.NormalizedPath, stream.Length, File.GetLastWriteTimeUtc(stream.SafeFileHandle));
            stream = null; // Ownership transfers only on success.
            return (result, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (null, Missing); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException) { return (null, Invalid); }
        finally
        {
            if (stream != null) await stream.DisposeAsync();
        }
    }

    internal static Task<(ResolvedDeliverableDirectory? Dir, DeliverableError? Error)> ResolveDirectoryAsync(
        PuddingDataPaths paths, WorkspacePathValidator validator, string workspaceId, string? projectBasePath,
        string? rawPath, CancellationToken ct, string? expectedRootId = null, Func<string?>? environmentReader = null)
    {
        var (path, error) = Resolve(paths, validator, workspaceId, projectBasePath, rawPath, ct,
            expectedRootId, environmentReader, directory: true);
        ResolvedDeliverableDirectory? result = path == null ? null : new(path.FullPath, path.NormalizedPath);
        return Task.FromResult((result, error));
    }

    private sealed record ResolvedPath(string FullPath, string NormalizedPath);

    private static (ResolvedPath? Path, DeliverableError? Error) Resolve(
        PuddingDataPaths paths, WorkspacePathValidator validator, string workspaceId, string? projectBasePath,
        string? rawPath, CancellationToken ct, string? expectedRootId, Func<string?>? environmentReader, bool directory)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(rawPath) || rawPath.Length > WorkspacePathValidator.MaxPathLength ||
            string.IsNullOrWhiteSpace(workspaceId) || !ValidSegment(workspaceId))
            return (null, Invalid);

        try
        {
            var managed = paths.WorkspaceRoot(workspaceId);
            var configured = !string.IsNullOrWhiteSpace(projectBasePath);
            // A tree reference is pinned to its own root. Only chat may discover the default repository.
            var pinned = expectedRootId != null;
            if (!pinned && !configured && workspaceId == "default")
                projectBasePath = DocumentPreviewPathPolicy.ResolveRoot(environmentReader);
            var project = !string.IsNullOrWhiteSpace(projectBasePath)
                ? DocumentPreviewPathPolicy.ResolveWorkspaceRoot(projectBasePath, validator)
                : null;
            if (project is null && (configured || !Directory.Exists(managed))) return (null, Unavailable);
            var primary = project ?? managed;
            if (pinned && expectedRootId != WorkspaceFileBrowserFactory.ComputeRootId(workspaceId, primary))
                return (null, new(WorkspaceErrorCodes.VersionConflict, "工作区目录已变更，请刷新后重新选择文件"));

            var unified = rawPath.Replace('\\', '/');
            if (unified.StartsWith("//", StringComparison.Ordinal)) return (null, Invalid);
            if (directory) unified = unified.TrimEnd('/');
            var absolute = Path.IsPathRooted(unified);
            var root = absolute ? MatchAbsoluteRoot(unified, managed, project, validator, ct) : primary;
            if (root is null || (pinned && root != primary)) return (null, Invalid);

            var relative = RelativePath(absolute ? unified[(root.Length + 1)..] : unified);
            if (relative is null || (!directory && relative == ".work")) return (null, Invalid);
            foreach (var (baseDir, file) in Candidates(root, relative, absolute || pinned, configured, managed))
            {
                var isManaged = baseDir == managed;
                if ((isManaged && (file.Equals("agents", StringComparison.OrdinalIgnoreCase) ||
                                    file.StartsWith("agents/", StringComparison.OrdinalIgnoreCase))) ||
                    !DocumentPreviewPathPolicy.TryResolveFullPath(baseDir, file, out var candidate) ||
                    (!isManaged && validator.IsForbiddenPath(candidate)))
                    return (null, Invalid);

                if (DocumentPreviewPathPolicy.IsRegularPath(candidate, directory, out var missing))
                    return (new(candidate, file), null);
                // Only a genuine miss may fall through to the next candidate.
                if (!missing)
                    return (null, !directory && DocumentPreviewPathPolicy.IsRegularPath(candidate, true, out _)
                        ? Invalid : Missing);
            }
            return (null, Missing);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (null, Missing); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException) { return (null, Invalid); }
    }

    private static IEnumerable<(string Root, string File)> Candidates(
        string root, string relative, bool absolute, bool configured, string managed)
    {
        yield return (root, relative);
        if (absolute || root == managed) yield break;

        // 前端子项目只接受固定的 src/ 简写，禁止按文件名递归搜索。
        if (relative.StartsWith("src/", PathComparison))
            yield return (root, "Source/PuddingPlatformAdmin/" + relative);
        if (!configured) yield return (managed, relative);
    }

    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static bool UnderRoot(string unified, string root) =>
        unified.StartsWith(root.Replace('\\', '/') + "/", PathComparison);

    private static string? MatchAbsoluteRoot(string unified, string managed, string? project,
        WorkspacePathValidator validator, CancellationToken ct)
    {
        if (!Path.IsPathFullyQualified(unified)) return null;
        if (UnderRoot(unified, managed)) return managed;
        if (project is null) return null;
        if (UnderRoot(unified, project)) return project;
        return RegisteredWorktree(project, unified, validator, ct);
    }

    private static string? RelativePath(string unified)
    {
        var segments = unified.Split('/').Where(segment => segment != ".").ToArray();
        // 仅放行根下的交付物目录 .work，其余隐藏段仍拒绝。
        var skip = segments.Length > 0 && segments[0] == ".work" ? 1 : 0;
        return segments.Length > 0 && segments.Skip(skip).All(ValidSegment) ? string.Join('/', segments) : null;
    }

    internal static bool ValidSegment(string segment) =>
        segment.Length > 0 && !segment.StartsWith('.') && !segment.EndsWith('.') && !segment.EndsWith(' ') &&
        !segment.Any(char.IsControl) && segment.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) < 0 &&
        !DeviceName().IsMatch(segment);

    [GeneratedRegex(@"^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[0-9¹²³]|LPT[0-9¹²³]) *(?:\.|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DeviceName();

    // 读取前复核已打开的句柄，防止校验后替换目录或通过硬链接读取其他文件。
    internal static bool IsExpectedFile(SafeFileHandle handle, string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var actual = new StringBuilder(path.Length + 8);
            var count = GetFinalPathNameByHandleW(handle, actual, (uint)actual.Capacity, 0);
            return count > 0 && count < actual.Capacity &&
                   actual.ToString().Equals(@"\\?\" + path, StringComparison.OrdinalIgnoreCase) &&
                   GetFileInformationByHandle(handle, out var info) && info.Links == 1;
        }
        if (OperatingSystem.IsLinux())
            return new FileInfo($"/proc/self/fd/{handle.DangerousGetHandle()}").LinkTarget == path &&
                   statx(handle, "", AtEmptyPath, StatxNlink | StatxType, out var stat) == 0 &&
                   (stat.Mask & (StatxNlink | StatxType)) == (StatxNlink | StatxType) &&
                   stat.Links == 1 && (stat.Mode & 0xf000) == 0x8000;
        return false;
    }

    // Linux statx uses a fixed-width layout independent of the CPU architecture.
    private const int AtEmptyPath = 0x1000;
    private const uint StatxType = 1, StatxNlink = 4;
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxStat
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint Links;
        [FieldOffset(28)] public ushort Mode;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int statx(SafeFileHandle fd, string path, int flags, uint mask, out LinuxStat stat);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public FileAttributes Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
        public uint Volume, LengthHigh, LengthLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint size, uint flags);
    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation info);
}
