using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Dtos;
using PuddingPlatform.Services;

namespace PuddingPlatform.Controllers.Api;

/// <summary>
/// 宿主机目录受权浏览与工作区项目基路径校验 API（仅 Admin JWT 可访问）。
/// 仅返回目录元信息，绝不列举文件内容；所有路径均经 <see cref="WorkspacePathValidator"/> 强制校验。
/// </summary>
[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Roles = "admin")]
[Route("api/filesystem")]
public sealed class FileSystemBrowseApiController(
    PlatformDbContext db,
    WorkspacePathValidator pathValidator) : ControllerBase
{
    private const int MaxDirectoryEntries = 500;

    private bool IsAdminAuthorized() => HttpContext is null || User.IsInRole("admin");

    /// <summary>GET /api/filesystem/directories?path=...</summary>
    [HttpGet("directories")]
    public ActionResult<BrowseDirectoriesResponse> ListDirectories([FromQuery] string? path = null)
    {
        if (!IsAdminAuthorized()) return Forbid();

        var shortcuts = BuildShortcuts();

        if (string.IsNullOrWhiteSpace(path))
        {
            return Ok(new BrowseDirectoriesResponse(
                CurrentPath: null,
                ParentPath: null,
                Shortcuts: shortcuts,
                Directories: []));
        }

        var check = pathValidator.ValidateForBrowse(path);
        if (!check.IsValid || string.IsNullOrWhiteSpace(check.NormalizedPath))
        {
            return BadRequest(new { message = check.Message, errorCode = check.ErrorCode });
        }

        var currentPath = check.NormalizedPath;
        var parentInfo = Directory.GetParent(currentPath);
        var parentPath = parentInfo?.FullName;
        if (parentPath is not null && pathValidator.IsForbiddenPath(parentPath, allowDriveRoot: true))
            parentPath = null;

        var entries = new List<DirectoryEntryDto>();
        try
        {
            var subDirs = Directory.EnumerateDirectories(currentPath)
                .OrderBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase);

            foreach (var dir in subDirs)
            {
                if (entries.Count >= MaxDirectoryEntries)
                    break;

                DirectoryInfo info;
                try
                {
                    info = new DirectoryInfo(dir);
                    if ((info.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0)
                        continue;
                }
                catch
                {
                    continue;
                }

                // 过滤禁止目录（系统目录、Pudding 数据目录及指向禁区的软链）
                var browseCheck = pathValidator.ValidateForBrowse(info.FullName);
                if (!browseCheck.IsValid)
                    continue;

                entries.Add(new DirectoryEntryDto(
                    Name: info.Name,
                    FullPath: info.FullName,
                    IsGitRepo: WorkspacePathValidator.IsGitRepository(info.FullName),
                    HasChildren: HasVisibleChildDirectory(info.FullName)));
            }
        }
        catch (UnauthorizedAccessException)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                message = "无权限读取该目录列表",
                errorCode = "access_denied",
            });
        }
        catch (IOException ex)
        {
            return BadRequest(new { message = $"读取目录失败：{ex.Message}", errorCode = "io_error" });
        }

        return Ok(new BrowseDirectoriesResponse(
            CurrentPath: currentPath,
            ParentPath: parentPath,
            Shortcuts: shortcuts,
            Directories: entries));
    }

    /// <summary>POST /api/filesystem/validate-directory</summary>
    [HttpPost("validate-directory")]
    public async Task<ActionResult<ValidateDirectoryResponse>> ValidateDirectory(
        [FromBody] ValidateDirectoryRequest req,
        CancellationToken ct)
    {
        if (!IsAdminAuthorized()) return Forbid();

        var result = pathValidator.ValidateDirectory(req.Path, req.CreateDirectoryIfMissing);

        var boundWorkspaceIds = new List<string>();
        if (!string.IsNullOrWhiteSpace(result.NormalizedPath))
        {
            var comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;

            var existingBindings = await db.Workspaces
                .AsNoTracking()
                .Where(w => w.ProjectBasePath != null)
                .Select(w => new { w.WorkspaceId, w.ProjectBasePath })
                .ToListAsync(ct);

            foreach (var item in existingBindings)
            {
                if (!string.IsNullOrWhiteSpace(req.ExcludeWorkspaceId)
                    && string.Equals(item.WorkspaceId, req.ExcludeWorkspaceId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (string.Equals(item.ProjectBasePath, result.NormalizedPath, comparison))
                {
                    boundWorkspaceIds.Add(item.WorkspaceId);
                }
            }
        }

        return Ok(new ValidateDirectoryResponse(
            IsValid: result.IsValid,
            NormalizedPath: result.NormalizedPath,
            Exists: result.Exists,
            Created: result.Created,
            CanCreate: result.CanCreate,
            IsGitRepo: result.IsGitRepo,
            IsWritable: result.IsWritable,
            ErrorCode: result.ErrorCode,
            Message: result.Message,
            BoundWorkspaceIds: boundWorkspaceIds));
    }

    private List<DirectoryShortcutDto> BuildShortcuts()
    {
        var shortcuts = new List<DirectoryShortcutDto>();

        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (!drive.IsReady)
                        continue;

                    if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable))
                        continue;

                    var label = string.IsNullOrWhiteSpace(drive.VolumeLabel)
                        ? drive.Name
                        : $"{drive.Name} ({drive.VolumeLabel})";

                    shortcuts.Add(new DirectoryShortcutDto(label, drive.RootDirectory.FullName, "drive"));
                }
                catch
                {
                    // Skip unreadable drive
                }
            }
        }
        catch
        {
            // Ignore drive enumeration failures on restricted environments
        }

        TryAddSpecialShortcut(shortcuts, "用户目录", Environment.SpecialFolder.UserProfile);
        TryAddSpecialShortcut(shortcuts, "文档", Environment.SpecialFolder.MyDocuments);

        return shortcuts;
    }

    private void TryAddSpecialShortcut(
        List<DirectoryShortcutDto> shortcuts,
        string label,
        Environment.SpecialFolder folder)
    {
        try
        {
            var path = Environment.GetFolderPath(folder);
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
                return;

            if (pathValidator.IsForbiddenPath(path, allowDriveRoot: false))
                return;

            shortcuts.Add(new DirectoryShortcutDto(label, path, "shortcut"));
        }
        catch
        {
            // Skip inaccessible special folder
        }
    }

    private static bool HasVisibleChildDirectory(string directoryPath)
    {
        try
        {
            foreach (var child in Directory.EnumerateDirectories(directoryPath))
            {
                try
                {
                    var attrs = System.IO.File.GetAttributes(child);
                    if ((attrs & (FileAttributes.Hidden | FileAttributes.System)) == 0)
                        return true;
                }
                catch
                {
                    // Ignore unreadable child
                }
            }
        }
        catch
        {
            // Ignore inaccessible directory
        }

        return false;
    }
}
