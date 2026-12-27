using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using PuddingCode.Configuration;
using PuddingCode.Core;

namespace PuddingPlatform.Services;

internal sealed record DeliverablePreviewResult(string? Kind, string? Content, string? Language = null,
    string? ErrorCode = null, string? Message = null);

/// <summary>聊天交付物只读预览。路径通过工作区、项目或已登记工作树校验后再读取。</summary>
internal static partial class DeliverablePreview
{
    internal const int ImageLimit = 8 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly DeliverablePreviewResult Invalid = new(null, null, ErrorCode: DocumentPreviewErrorCodes.InvalidPath,
        Message: "路径无效或超出当前工作区，无法预览");
    private static readonly DeliverablePreviewResult Unavailable = new(null, null, ErrorCode: DocumentPreviewErrorCodes.RootUnavailable,
        Message: "工作区目录不可用，请检查工作区设置");
    private static readonly DeliverablePreviewResult Missing = new(null, null, ErrorCode: DocumentPreviewErrorCodes.NotFound,
        Message: "文件不存在或无法读取，不支持预览链接文件");
    private static readonly DeliverablePreviewResult Unsupported = new(null, null, ErrorCode: DocumentPreviewErrorCodes.UnsupportedType,
        Message: "暂不支持该文件，请选择 Markdown、UTF-8 文本、代码或常见图片");

    internal static async Task<DeliverablePreviewResult> ReadAsync(PuddingDataPaths paths, WorkspacePathValidator validator,
        string workspaceId, string? projectBasePath, string? path, CancellationToken ct,
        Func<string?>? environmentReader = null)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > WorkspacePathValidator.MaxPathLength ||
            string.IsNullOrWhiteSpace(workspaceId) || !ValidSegment(workspaceId))
            return Invalid;

        try
        {
            var managed = paths.WorkspaceRoot(workspaceId);
            var configured = !string.IsNullOrWhiteSpace(projectBasePath);
            // 只有默认工作区可自动发现宿主仓库。显式项目失效时不得换用其他项目。
            if (!configured && workspaceId == "default")
                projectBasePath = DocumentPreviewPathPolicy.ResolveRoot(environmentReader);
            var project = !string.IsNullOrWhiteSpace(projectBasePath)
                ? DocumentPreviewPathPolicy.ResolveWorkspaceRoot(projectBasePath, validator)
                : null;
            if (project is null && (configured || !Directory.Exists(managed))) return Unavailable;

            var unified = path.Replace('\\', '/');
            if (unified.StartsWith("//", StringComparison.Ordinal)) return Invalid;
            var absolute = Path.IsPathRooted(unified);
            var root = absolute
                ? MatchAbsoluteRoot(unified, managed, project, validator, ct)
                : project ?? managed;
            if (root is null) return Invalid;

            var relative = RelativePath(absolute ? unified[(root.Length + 1)..] : unified);
            if (relative is null) return Invalid;
            var (kind, language) = Classify(relative);
            if (kind is null) return Unsupported;

            string? fullPath = null;
            foreach (var (directory, file) in Candidates(root, relative, absolute, configured, managed))
            {
                var isManaged = directory == managed;
                if ((isManaged && file.StartsWith("agents/", StringComparison.OrdinalIgnoreCase)) ||
                    !DocumentPreviewPathPolicy.TryResolveFullPath(directory, file, out var candidate) ||
                    (!isManaged && validator.IsForbiddenPath(candidate)))
                    return Invalid;

                // 从卷根逐段检查。仅当文件确实缺失时再试下一条，拒绝链接和访问失败后不重试。
                if (DocumentPreviewPathPolicy.IsRegularPath(candidate, directory: false, out var missing))
                {
                    fullPath = candidate;
                    break;
                }
                if (!missing) return Missing;
            }
            if (fullPath is null) return Missing;

            await using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read,
                FileShare.Read, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (!IsExpectedFile(stream.SafeFileHandle, fullPath)) return Invalid;
            var limit = kind == "image" ? ImageLimit : DocumentPreviewPathPolicy.MaxContentBytes;
            var length = stream.Length;
            if (length > limit)
                return new(null, null, ErrorCode: DocumentPreviewErrorCodes.TooLarge,
                    Message: $"文件超过 {limit / 1024 / 1024} MiB 预览上限");

            var bytes = new byte[length];
            await stream.ReadExactlyAsync(bytes, ct);
            if (kind == "image")
            {
                var header = InspectImage(bytes);
                if (header is null || header.Width is <= 0 or > VisionImageInspector.MaxImageEdgePixels ||
                    header.Height is <= 0 or > VisionImageInspector.MaxImageEdgePixels)
                    return Unsupported;
                return new(kind, $"data:{header.MimeType};base64,{Convert.ToBase64String(bytes)}");
            }

            return new(kind, DecodeText(bytes), language);
        }
        catch (DecoderFallbackException) { return Unsupported; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Missing; }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException) { return Invalid; }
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
        var skip = segments.Length > 1 && segments[0] == ".work" ? 1 : 0;
        return segments.Length > 0 && segments.Skip(skip).All(ValidSegment) ? string.Join('/', segments) : null;
    }

    internal static bool ValidSegment(string segment) =>
        segment.Length > 0 && !segment.StartsWith('.') && !segment.EndsWith('.') && !segment.EndsWith(' ') &&
        !segment.Any(char.IsControl) && segment.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) < 0 &&
        !DeviceName().IsMatch(segment);

    [GeneratedRegex(@"^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[0-9¹²³]|LPT[0-9¹²³]) *(?:\.|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DeviceName();

    internal static string DecodeText(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Contains((byte)0)) throw new DecoderFallbackException();
        if (bytes.StartsWith(Encoding.UTF8.Preamble)) bytes = bytes[Encoding.UTF8.Preamble.Length..];
        return Utf8.GetString(bytes);
    }

    internal static (string? Kind, string? Language) Classify(string relative)
    {
        var ext = Path.GetExtension(relative).ToLowerInvariant();
        return ext switch
        {
            ".md" or ".markdown" => ("markdown", null),
            ".txt" or ".log" => ("text", null),
            ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" => ("image", null),
            _ when Language(ext) is { } language => ("code", language),
            _ => (null, null)
        };
    }

    private static string? Language(string ext) => ext switch
    {
        ".js" or ".mjs" or ".cjs" => "javascript",
        ".ts" or ".mts" or ".cts" => "typescript",
        ".jsx" or ".tsx" or ".css" or ".java" or ".go" or ".sql" or ".c" or ".cpp" or ".py" => ext[1..],
        ".h" or ".hpp" or ".cc" => "cpp",
        ".cs" => "csharp",
        ".rs" => "rust",
        ".sh" or ".bash" => "bash",
        ".ps1" or ".psm1" => "powershell",
        ".xml" or ".html" or ".htm" or ".csproj" => "markup",
        ".yaml" or ".yml" => "yaml",
        _ => null,
    };

    private static ImageHeaderInfo? InspectImage(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 13 && (bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8)))
            return new("image/gif", BinaryPrimitives.ReadUInt16LittleEndian(bytes[6..]),
                BinaryPrimitives.ReadUInt16LittleEndian(bytes[8..]));
        return VisionImageInspector.InspectPrefix(bytes);
    }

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
            return new FileInfo($"/proc/self/fd/{handle.DangerousGetHandle()}").LinkTarget == path;
        return false;
    }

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
