using PuddingCode.Configuration;

namespace PuddingPlatform.Services;

public sealed record WorkspacePathValidationResult(
    bool IsValid,
    string? NormalizedPath,
    bool Exists,
    bool Created,
    bool CanCreate,
    bool IsGitRepo,
    bool IsWritable,
    string? ErrorCode,
    string? Message);

/// <summary>
/// 服务端统一的工作区项目基路径校验器（Fail-Closed）。
/// 规则：
/// 1. null / 全空白规整为 null（表示使用默认托管目录）；
/// 2. 长度 <= 1024，禁止控制字符、通配符、UNC 网络路径与设备路径；
/// 3. 必须是绝对路径；
/// 4. 禁止盘符根 / 文件系统根；
/// 5. 禁止操作系统敏感目录及其子目录；
/// 6. 禁止 Pudding DataRoot 及其内部目录；
/// 7. 存在软链/重解析点时解析真实目标并复核全部黑名单，防软链逃逸；
/// 8. 默认要求目录已存在且非文件；仅在 createDirectoryIfMissing=true 且父目录已存在时安全创建。
/// </summary>
public sealed class WorkspacePathValidator
{
    public const int MaxPathLength = 1024;

    private static readonly char[] ForbiddenChars = ['\0', '\r', '\n', '*', '?', '<', '>', '"', '|'];
    private static readonly string[] UnixSystemRoots =
    [
        "/etc", "/usr", "/bin", "/sbin", "/var", "/System", "/Library",
        "/proc", "/sys", "/dev", "/boot", "/root"
    ];

    private readonly string? _dataRootNormalized;
    private readonly IReadOnlyList<string> _systemRootsNormalized;
    private readonly StringComparison _pathComparison;

    public WorkspacePathValidator(
        PuddingDataPaths? dataPaths = null,
        IEnumerable<string>? extraForbiddenSystemRoots = null)
    {
        _pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        _dataRootNormalized = NormalizeRootCandidate(dataPaths?.DataRoot);

        var roots = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        if (OperatingSystem.IsWindows())
        {
            AddIfPresent(roots, Environment.GetFolderPath(Environment.SpecialFolder.Windows));
            AddIfPresent(roots, Environment.GetFolderPath(Environment.SpecialFolder.System));
            AddIfPresent(roots, Environment.GetFolderPath(Environment.SpecialFolder.SystemX86));
            AddIfPresent(roots, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
            AddIfPresent(roots, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
            AddIfPresent(roots, Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData));
        }

        foreach (var unixRoot in UnixSystemRoots)
        {
            roots.Add(unixRoot);
        }

        if (extraForbiddenSystemRoots is not null)
        {
            foreach (var extra in extraForbiddenSystemRoots)
                AddIfPresent(roots, extra);
        }

        _systemRootsNormalized = roots.ToList();
    }

    public WorkspacePathValidationResult ValidateDirectory(
        string? rawPath,
        bool createDirectoryIfMissing = false)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return new WorkspacePathValidationResult(
                IsValid: true,
                NormalizedPath: null,
                Exists: false,
                Created: false,
                CanCreate: false,
                IsGitRepo: false,
                IsWritable: false,
                ErrorCode: null,
                Message: "未设置项目基路径，将使用系统默认工作区目录");
        }

        var basicError = ValidateFormatAndNormalize(
            rawPath,
            allowDriveRoot: false,
            out var normalizedPath);
        if (basicError is not null)
            return basicError;

        var policyError = ValidateSecurityPolicies(normalizedPath!);
        if (policyError is not null)
            return policyError;

        if (File.Exists(normalizedPath))
        {
            return Fail("path_is_file", "目标路径指向一个文件而非目录", normalizedPath);
        }

        var exists = Directory.Exists(normalizedPath);
        var created = false;

        if (!exists)
        {
            var parent = Path.GetDirectoryName(normalizedPath);
            var parentExists = !string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent);

            if (!createDirectoryIfMissing)
            {
                return new WorkspacePathValidationResult(
                    IsValid: false,
                    NormalizedPath: normalizedPath,
                    Exists: false,
                    Created: false,
                    CanCreate: parentExists,
                    IsGitRepo: false,
                    IsWritable: false,
                    ErrorCode: "directory_not_found",
                    Message: parentExists
                        ? "目录不存在（可勾选创建目录）"
                        : "目录及其父目录不存在");
            }

            if (!parentExists)
            {
                return Fail("parent_directory_not_found", "父目录不存在，无法安全创建目标目录", normalizedPath);
            }

            try
            {
                Directory.CreateDirectory(normalizedPath!);
                exists = true;
                created = true;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                return Fail("directory_create_failed", $"无法创建目录：{ex.Message}", normalizedPath);
            }

            // 创建后再做一次安全复核（防并发替换软链）
            var postCreateError = ValidateSecurityPolicies(normalizedPath!);
            if (postCreateError is not null)
                return postCreateError;
        }

        var isGitRepo = IsGitRepository(normalizedPath!);
        var isWritable = ProbeDirectoryWritable(normalizedPath!);

        return new WorkspacePathValidationResult(
            IsValid: true,
            NormalizedPath: normalizedPath,
            Exists: exists,
            Created: created,
            CanCreate: false,
            IsGitRepo: isGitRepo,
            IsWritable: isWritable,
            ErrorCode: null,
            Message: created ? "目录已创建并校验通过" : (isWritable ? "目录有效" : "目录存在但无写入权限"));
    }

    /// <summary>
    /// 只读校验，不探测写入。目录浏览允许盘符根目录，项目文档预览必须关闭该选项。
    /// 两种场景均禁止 UNC/设备路径、系统目录、Pudding 数据目录及软链逃逸。
    /// </summary>
    public WorkspacePathValidationResult ValidateForBrowse(string rawPath, bool allowDriveRoot = true)
    {
        var basicError = ValidateFormatAndNormalize(
            rawPath,
            allowDriveRoot,
            out var normalizedPath);
        if (basicError is not null)
            return basicError;

        var policyError = ValidateSecurityPolicies(normalizedPath!, allowDriveRoot);
        if (policyError is not null)
            return policyError;

        if (!Directory.Exists(normalizedPath))
            return Fail("directory_not_found", "目录不存在", normalizedPath);

        return new WorkspacePathValidationResult(
            IsValid: true,
            NormalizedPath: normalizedPath,
            Exists: true,
            Created: false,
            CanCreate: false,
            IsGitRepo: IsGitRepository(normalizedPath!),
            IsWritable: false,
            ErrorCode: null,
            Message: "目录可浏览");
    }

    public bool IsForbiddenPath(string fullPath, bool allowDriveRoot = false)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
            return true;

        if (!allowDriveRoot && IsDriveOrFilesystemRoot(fullPath))
            return true;

        if (IsUnderDataRoot(fullPath))
            return true;

        if (IsUnderSystemDirectory(fullPath))
            return true;

        return false;
    }

    public static bool IsGitRepository(string directoryPath)
    {
        try
        {
            var dotGit = Path.Combine(directoryPath, ".git");
            return Directory.Exists(dotGit) || File.Exists(dotGit);
        }
        catch
        {
            return false;
        }
    }

    private WorkspacePathValidationResult? ValidateFormatAndNormalize(
        string rawPath,
        bool allowDriveRoot,
        out string? normalizedPath)
    {
        normalizedPath = null;
        var trimmed = rawPath.Trim();

        if (trimmed.Length > MaxPathLength)
            return Fail("path_too_long", $"路径长度不能超过 {MaxPathLength} 个字符");

        // 禁止 UNC (\\server\share, //server/share) 与 Windows 设备/扩展前缀 (\\.\, \\?\, \??\)
        // 放在通配符检查之前，确保 \\?\C:\... 返回精确的 unc_or_device_path_forbidden 错误码
        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal)
            || trimmed.StartsWith("//", StringComparison.Ordinal)
            || trimmed.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            return Fail("unc_or_device_path_forbidden", "禁止绑定 UNC 网络路径或设备路径");
        }

        if (trimmed.IndexOfAny(ForbiddenChars) >= 0 || trimmed.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            return Fail("invalid_characters", "路径包含非法字符或通配符");

        // 禁止任意控制字符
        foreach (var ch in trimmed)
        {
            if (char.IsControl(ch))
                return Fail("invalid_characters", "路径不能包含控制字符");
        }

        // 检查非法冒号（仅允许 Windows 驱动器前缀如 D:\）
        var colonIndex = trimmed.IndexOf(':');
        if (colonIndex >= 0)
        {
            var validDriveColon = colonIndex == 1 && char.IsAsciiLetter(trimmed[0])
                && trimmed.IndexOf(':', 2) < 0;
            if (!validDriveColon)
                return Fail("invalid_characters", "路径包含非法冒号字符");
        }

        if (!Path.IsPathFullyQualified(trimmed))
            return Fail("not_absolute_path", "项目基路径必须是完整的绝对路径");

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(trimmed);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Fail("invalid_path", $"路径格式无效：{ex.Message}");
        }

        // 再次拦截规范化后意外变成 UNC/设备的路径
        if (fullPath.StartsWith(@"\\", StringComparison.Ordinal)
            || fullPath.StartsWith("//", StringComparison.Ordinal))
        {
            return Fail("unc_or_device_path_forbidden", "禁止绑定 UNC 网络路径或设备路径");
        }

        var isRoot = IsDriveOrFilesystemRoot(fullPath);
        if (isRoot && !allowDriveRoot)
            return Fail("drive_root_forbidden", "禁止将磁盘根目录或文件系统根目录作为项目基路径", fullPath);

        normalizedPath = isRoot
            ? fullPath
            : fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        return null;
    }

    private WorkspacePathValidationResult? ValidateSecurityPolicies(
        string normalizedPath,
        bool allowDriveRoot = false)
    {
        if (!allowDriveRoot && IsDriveOrFilesystemRoot(normalizedPath))
            return Fail("drive_root_forbidden", "禁止将磁盘根目录或文件系统根目录作为项目基路径", normalizedPath);

        if (IsUnderDataRoot(normalizedPath))
            return Fail("data_directory_forbidden", "禁止将 Pudding 数据目录或其内部子目录作为项目基路径", normalizedPath);

        if (IsUnderSystemDirectory(normalizedPath))
            return Fail("system_directory_forbidden", "禁止将操作系统受保护目录作为项目基路径", normalizedPath);

        // 检查路径各祖先段及目标本身是否存在软链 / Junction / 重解析点逃逸
        var symlinkError = ValidateNoSymlinkEscape(normalizedPath, allowDriveRoot);
        if (symlinkError is not null)
            return symlinkError;

        return null;
    }

    private WorkspacePathValidationResult? ValidateNoSymlinkEscape(
        string normalizedPath,
        bool allowDriveRoot)
    {
        var root = Path.GetPathRoot(normalizedPath);
        if (string.IsNullOrEmpty(root))
            return null;

        var relative = normalizedPath.Length > root.Length
            ? normalizedPath[root.Length..].TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            : string.Empty;

        if (string.IsNullOrEmpty(relative))
            return null;

        var segments = relative.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        var current = root;
        for (var i = 0; i < segments.Length; i++)
        {
            current = Path.Combine(current, segments[i]);
            if (!Directory.Exists(current) && !File.Exists(current))
                break;

            FileAttributes attrs;
            try
            {
                attrs = File.GetAttributes(current);
            }
            catch
            {
                return Fail("symlink_escape_forbidden", "无法读取目录属性，拒绝存在安全风险的路径", normalizedPath);
            }

            if ((attrs & FileAttributes.ReparsePoint) == 0)
                continue;

            FileSystemInfo? resolvedTarget;
            try
            {
                resolvedTarget = Directory.Exists(current)
                    ? Directory.ResolveLinkTarget(current, returnFinalTarget: true)
                    : File.ResolveLinkTarget(current, returnFinalTarget: true);
            }
            catch
            {
                return Fail("symlink_escape_forbidden", "检测到无法解析的符号链接或重解析点，已拒绝访问", normalizedPath);
            }

            if (resolvedTarget is null || string.IsNullOrWhiteSpace(resolvedTarget.FullName))
                return Fail("symlink_escape_forbidden", "检测到未解析的符号链接或挂载点，已拒绝访问", normalizedPath);

            var resolvedBase = resolvedTarget.FullName;
            // 处理 Windows Extended-length 前缀 (\\?\C:\...)
            if (resolvedBase.StartsWith(@"\\?\", StringComparison.Ordinal))
            {
                resolvedBase = resolvedBase.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)
                    ? @"\\" + resolvedBase[8..]
                    : resolvedBase[4..];
            }

            var remainingSegments = segments.Skip(i + 1).ToArray();
            var effectiveResolvedPath = remainingSegments.Length > 0
                ? Path.Combine([resolvedBase, .. remainingSegments])
                : resolvedBase;

            if (effectiveResolvedPath.StartsWith(@"\\", StringComparison.Ordinal)
                || effectiveResolvedPath.StartsWith("//", StringComparison.Ordinal))
            {
                return Fail("symlink_escape_forbidden", "符号链接指向 UNC 网络或设备路径，已拒绝", normalizedPath);
            }

            string canonicalResolved;
            try
            {
                canonicalResolved = Path.GetFullPath(effectiveResolvedPath);
            }
            catch
            {
                return Fail("symlink_escape_forbidden", "符号链接目标路径无效，已拒绝", normalizedPath);
            }

            var resolvedIsRoot = IsDriveOrFilesystemRoot(canonicalResolved);
            if (!resolvedIsRoot)
                canonicalResolved = canonicalResolved.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            if ((!allowDriveRoot && resolvedIsRoot)
                || IsUnderDataRoot(canonicalResolved)
                || IsUnderSystemDirectory(canonicalResolved))
            {
                return Fail(
                    "symlink_escape_forbidden",
                    "检测到符号链接逃逸到受限目录（盘符根、系统目录或数据目录内部），已拒绝",
                    normalizedPath);
            }
        }

        return null;
    }

    private bool IsUnderDataRoot(string candidatePath)
        => _dataRootNormalized is not null && IsSameOrDescendant(candidatePath, _dataRootNormalized);

    private bool IsUnderSystemDirectory(string candidatePath)
    {
        foreach (var sysRoot in _systemRootsNormalized)
        {
            if (IsSameOrDescendant(candidatePath, sysRoot))
                return true;
        }

        return false;
    }

    private bool IsSameOrDescendant(string candidate, string root)
    {
        var normalizedCandidate = NormalizeComparablePath(candidate);
        var normalizedRoot = NormalizeComparablePath(root);

        if (string.Equals(normalizedCandidate, normalizedRoot, _pathComparison))
            return true;

        if (!normalizedCandidate.StartsWith(normalizedRoot, _pathComparison))
            return false;

        if (normalizedRoot.Length == 0)
            return false;

        var boundaryChar = normalizedCandidate[normalizedRoot.Length];
        return boundaryChar == Path.DirectorySeparatorChar || boundaryChar == Path.AltDirectorySeparatorChar;
    }

    private static bool IsDriveOrFilesystemRoot(string fullPath)
    {
        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root))
            return false;

        var trimmedPath = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var trimmedRoot = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(trimmedPath, trimmedRoot, StringComparison.OrdinalIgnoreCase);
    }

    private static string? NormalizeRootCandidate(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        try
        {
            return Path.GetFullPath(path.Trim())
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return null;
        }
    }

    private static void AddIfPresent(HashSet<string> set, string? path)
    {
        var normalized = NormalizeRootCandidate(path);
        if (!string.IsNullOrWhiteSpace(normalized))
            set.Add(normalized);
    }

    private static string NormalizeComparablePath(string path)
        => path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar)
            .TrimEnd(Path.DirectorySeparatorChar);

    private static bool ProbeDirectoryWritable(string directoryPath)
    {
        var probeFile = Path.Combine(directoryPath, $".pudding-write-probe-{Guid.NewGuid():N}.tmp");
        try
        {
            using var stream = new FileStream(
                probeFile,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 1,
                FileOptions.DeleteOnClose);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static WorkspacePathValidationResult Fail(
        string errorCode,
        string message,
        string? normalizedPath = null) => new(
            IsValid: false,
            NormalizedPath: normalizedPath,
            Exists: false,
            Created: false,
            CanCreate: false,
            IsGitRepo: false,
            IsWritable: false,
            ErrorCode: errorCode,
            Message: message);
}
