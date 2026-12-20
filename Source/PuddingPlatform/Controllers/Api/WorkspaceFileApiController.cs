using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Configuration;
using PuddingPlatform.Data;
using PuddingPlatform.Services;

namespace PuddingPlatform.Controllers.Api;

/// <summary>
/// 统一执行工作区读权限检查。Shell 文档页只接收文档相对路径，
/// 聊天交付物由 DeliverablePreview 按当前工作区允许的根目录校验。
/// </summary>
[Authorize]
[WorkspaceEvidenceAccess(readOnly: true)]
[ApiController]
[Route("api/workspaces/{workspaceId}/files")]
public sealed class WorkspaceFileApiController(
    PlatformDbContext db,
    ILogger<WorkspaceFileApiController> logger,
    WorkspacePathValidator pathValidator) : ControllerBase
{
    [HttpGet("preview")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Preview(
        string workspaceId,
        [FromQuery] string? path,
        [FromServices] PuddingDataPaths paths,
        CancellationToken ct)
    {
        var workspace = await db.Workspaces.AsNoTracking()
            .Where(w => w.WorkspaceId == workspaceId)
            .Select(w => new { w.WorkspaceId, w.ProjectBasePath })
            .SingleOrDefaultAsync(ct);
        if (workspace is null) return NotFound();

        var result = await DeliverablePreview.ReadAsync(paths, pathValidator, workspace.WorkspaceId,
            workspace.ProjectBasePath, path, ct);
        if (result.ErrorCode is not null)
            return Fail(result.ErrorCode, result.Message!, workspaceId, path);

        return Ok(new { kind = result.Kind, content = result.Content, language = result.Language });
    }

    [HttpGet("content")]
    public async Task<IActionResult> GetContent(
        string workspaceId,
        [FromQuery] string? path,
        CancellationToken ct)
    {
        var workspace = await db.Workspaces.AsNoTracking()
            .Where(w => w.WorkspaceId == workspaceId)
            .Select(w => new { w.ProjectBasePath })
            .SingleOrDefaultAsync(ct);
        if (workspace is null)
            return NotFound(new { message = $"Workspace '{workspaceId}' 不存在" });

        if (!DocumentPreviewPathPolicy.TryNormalize(path, out var normalized, out var errorCode, out var errorMessage))
            return Fail(errorCode!, errorMessage!, workspaceId, path);

        var root = DocumentPreviewPathPolicy.ResolveWorkspaceRoot(workspace.ProjectBasePath, pathValidator);
        if (root is null)
        {
            logger.LogWarning(
                "[WorkspaceFile] 文档根目录不可用 workspace={WorkspaceId} base={BaseDir}",
                workspaceId,
                AppContext.BaseDirectory);
            return Fail(
                DocumentPreviewErrorCodes.RootUnavailable,
                string.IsNullOrWhiteSpace(workspace.ProjectBasePath)
                    ? "无法确定文档根目录，请在工作区设置中指定项目基路径或配置 PUDDING_DOCS_ROOT"
                    : "项目目录不可用，请在工作区设置中检查项目基路径",
                workspaceId,
                path);
        }

        if (!DocumentPreviewPathPolicy.TryResolveFullPath(root, normalized, out var fullPath))
            return Fail(DocumentPreviewErrorCodes.InvalidPath, "路径落在文档根目录之外", workspaceId, path);

        var info = new FileInfo(fullPath);
        if (!DocumentPreviewPathPolicy.IsRegularFile(root, normalized) || !info.Exists)
            return Fail(DocumentPreviewErrorCodes.NotFound, "文件不存在", workspaceId, path);

        if (info.Length > DocumentPreviewPathPolicy.MaxContentBytes)
        {
            return Fail(
                DocumentPreviewErrorCodes.TooLarge,
                $"文件超过 {DocumentPreviewPathPolicy.MaxContentBytes / 1024 / 1024} MiB 上限",
                workspaceId,
                path);
        }

        string content;
        try
        {
            content = await System.IO.File.ReadAllTextAsync(fullPath, Encoding.UTF8, ct);
        }
        catch (OperationCanceledException)
        {
            // 客户端断开：不需要错误响应，直接返回空 499 语义由框架处理。
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "[WorkspaceFile] 读取失败 workspace={WorkspaceId} path={Path}", workspaceId, normalized);
            return Fail(DocumentPreviewErrorCodes.NotFound, "文件无法读取", workspaceId, path);
        }

        return Ok(new
        {
            path = normalized,
            name = Path.GetFileName(fullPath),
            size = info.Length,
            content,
        });
    }

    private ObjectResult Fail(string errorCode, string message, string workspaceId, string? path)
    {
        var status = errorCode switch
        {
            DocumentPreviewErrorCodes.RootUnavailable => StatusCodes.Status503ServiceUnavailable,
            DocumentPreviewErrorCodes.TooLarge => StatusCodes.Status413PayloadTooLarge,
            DocumentPreviewErrorCodes.UnsupportedType => StatusCodes.Status415UnsupportedMediaType,
            DocumentPreviewErrorCodes.InvalidPath => StatusCodes.Status400BadRequest,
            _ => StatusCodes.Status404NotFound,
        };

        return StatusCode(status, new { errorCode, message, path });
    }
}
