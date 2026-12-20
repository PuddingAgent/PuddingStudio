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

/// <summary>聊天交付物只读预览。根目录只来自已授权工作区，不探测宿主仓库，也不跨根重试。</summary>
internal static partial class DeliverablePreview
{
    private const int ImageLimit = 8 * 1024 * 1024;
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
        string workspaceId, string? projectBasePath, string? path, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > WorkspacePathValidator.MaxPathLength ||
            string.IsNullOrWhiteSpace(workspaceId) || !ValidSegment(workspaceId))
            return Invalid;

        try
        {
            var managed = string.IsNullOrWhiteSpace(projectBasePath);
            var root = managed ? paths.WorkspaceRoot(workspaceId)
                : DocumentPreviewPathPolicy.ResolveWorkspaceRoot(projectBasePath, validator);
            if (root is null || !Directory.Exists(root)) return Unavailable;

            var relative = RelativePath(root, path);
            if (relative is null ||
                (managed && relative.StartsWith("agents/", StringComparison.OrdinalIgnoreCase)) ||
                !DocumentPreviewPathPolicy.TryResolveFullPath(root, relative, out var fullPath) ||
                (!managed && validator.IsForbiddenPath(fullPath)))
                return Invalid;

            var ext = Path.GetExtension(relative).ToLowerInvariant();
            var kind = ext switch
            {
                ".md" or ".markdown" => "markdown",
                ".txt" or ".log" => "text",
                ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" => "image",
                _ => "code",
            };
            var language = Language(ext);
            if (kind == "code" && language is null) return Unsupported;

            // 从卷根开始检查，包含工作区根自身和所有父目录，避免目录联接指向其他工作区。
            var volume = Path.GetPathRoot(fullPath)!;
            if (!DocumentPreviewPathPolicy.IsRegularFile(volume, fullPath[volume.Length..].Replace('\\', '/')))
                return Missing;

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

            if (bytes.AsSpan().Contains((byte)0)) return Unsupported;
            var offset = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? Encoding.UTF8.Preamble.Length : 0;
            return new(kind, Utf8.GetString(bytes, offset, bytes.Length - offset), language);
        }
        catch (DecoderFallbackException) { return Unsupported; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Missing; }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException) { return Invalid; }
    }

    private static string? RelativePath(string root, string path)
    {
        var unified = path.Replace('\\', '/');
        if (unified.StartsWith("//", StringComparison.Ordinal)) return null;
        if (Path.IsPathRooted(unified))
        {
            var prefix = Path.GetFullPath(root).Replace('\\', '/').TrimEnd('/') + "/";
            if (!unified.StartsWith(prefix, OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                return null;
            unified = unified[prefix.Length..];
        }

        var segments = unified.Split('/').Where(segment => segment != ".").ToArray();
        return segments.Length > 0 && segments.All(ValidSegment) ? string.Join('/', segments) : null;
    }

    private static bool ValidSegment(string segment) =>
        segment.Length > 0 && !segment.StartsWith('.') && !segment.EndsWith('.') && !segment.EndsWith(' ') &&
        !segment.Any(char.IsControl) && segment.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) < 0 &&
        !DeviceName().IsMatch(segment);

    [GeneratedRegex(@"^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[0-9¹²³]|LPT[0-9¹²³]) *(?:\.|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DeviceName();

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
    private static bool IsExpectedFile(SafeFileHandle handle, string path)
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
