using System.Diagnostics;
using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;
using PuddingCode.Configuration;
using PuddingDeliverables;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Data;
using PuddingPlatform.Security;
using PuddingPlatform.Services;
using PuddingWorkspace.Contracts;
using PuddingWorkspace;

namespace PuddingPlatform.Controllers.Api;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DownloadTicketRequest(string? Path, string? RootId = null, string? Disposition = null);

/// <summary>
/// 统一执行工作区读权限检查。Shell 文档页只接收文档相对路径，
/// 聊天交付物由 DeliverablePathResolver 按当前工作区允许的根目录校验。
/// </summary>
[Authorize]
[WorkspaceEvidenceAccess(readOnly: true)]
[ApiController]
[Route("api/workspaces/{workspaceId}/files")]
public sealed partial class WorkspaceFileApiController(
    PlatformDbContext db,
    ILogger<WorkspaceFileApiController> logger,
    WorkspacePathValidator pathValidator,
    ILoggerFactory? loggerFactory = null,
    IConfiguration? configuration = null) : ControllerBase
{
    [HttpGet("tree")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public Task<IActionResult> Tree(string workspaceId, [FromServices] WorkspaceFileBrowserFactory factory,
        [FromQuery] string? rootId, [FromQuery] string? path, [FromQuery] string? filter,
        CancellationToken ct, [FromQuery] int offset = 0, [FromQuery] int limit = 100) =>
        Browse(workspaceId, factory, browser =>
            Task.FromResult(browser.Tree(rootId, path, filter, offset, limit, ct)), ct);

    [HttpGet("lines")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public Task<IActionResult> Lines(string workspaceId, [FromServices] WorkspaceFileBrowserFactory factory,
        [FromQuery] string? rootId, [FromQuery] string? path, [FromQuery] int startLine,
        [FromQuery] int endLine, [FromQuery] string? versionRef, CancellationToken ct) =>
        Browse(workspaceId, factory, browser =>
            browser.LinesAsync(rootId, path, startLine, endLine, versionRef, ct), ct);

    private async Task<IActionResult> Browse<T>(string workspaceId, WorkspaceFileBrowserFactory factory,
        Func<WorkspaceFileBrowser, Task<T>> read, CancellationToken ct)
    {
        // 空白或重复的锚点不能被模型绑定静默降级为读取最新版本。
        foreach (var key in new[] { "rootId", "versionRef" })
            if (Request.Query.TryGetValue(key, out var value) &&
                (value.Count != 1 || string.IsNullOrWhiteSpace(value[0])))
                return BadRequest(new { errorCode = WorkspaceErrorCodes.RequestInvalid, message = "引用无效，请重新选择文件" });
        try
        {
            var browser = await factory.OpenAsync(workspaceId, ChatOwner.Authenticated(User), ct);
            return Ok(await read(browser));
        }
        catch (WorkspaceException ex)
        {
            var status = ex.Code switch
            {
                WorkspaceErrorCodes.PathRejected or WorkspaceErrorCodes.RequestInvalid => StatusCodes.Status400BadRequest,
                WorkspaceErrorCodes.VersionConflict => StatusCodes.Status409Conflict,
                WorkspaceErrorCodes.TooLarge => StatusCodes.Status413PayloadTooLarge,
                WorkspaceErrorCodes.Unsupported => StatusCodes.Status415UnsupportedMediaType,
                WorkspaceErrorCodes.RangeNotSatisfiable => StatusCodes.Status416RangeNotSatisfiable,
                WorkspaceErrorCodes.SourceUnavailable => StatusCodes.Status503ServiceUnavailable,
                _ => StatusCodes.Status404NotFound
            };
            return StatusCode(status, new { errorCode = ex.Code, message = ex.Message });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return NotFound(new { errorCode = WorkspaceErrorCodes.NotFound, message = "文件或目录无法读取，请刷新列表" });
        }
    }

    [HttpGet("preview")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Preview(
        string workspaceId,
        [FromQuery] string? path,
        [FromServices] PuddingDataPaths paths,
        CancellationToken ct,
        [FromQuery] bool extended = false,
        [FromQuery] string? rootId = null)
    {
        var workspace = await db.Workspaces.AsNoTracking()
            .Where(w => w.WorkspaceId == workspaceId)
            .Select(w => new { w.WorkspaceId, w.ProjectBasePath })
            .SingleOrDefaultAsync(ct);
        if (workspace is null) return NotFound();

        if (extended && Request.Query.TryGetValue("rootId", out var anchor) &&
            (anchor.Count != 1 || string.IsNullOrWhiteSpace(anchor[0])))
            return Fail(WorkspaceErrorCodes.RequestInvalid, "目录引用无效，请重新选择文件", workspaceId, null);
        var result = await DeliverablePreview.ReadAsync(paths, pathValidator, workspace.WorkspaceId,
            workspace.ProjectBasePath, path, ct, extended: extended, rootId: extended ? rootId : null);
        if (result.ErrorCode is not null)
            return Fail(result.ErrorCode, result.Message!, workspaceId, path, result.Meta);

        if (result.Archive is { } archive)
            return Ok(new { kind = result.Kind, content = archive.Entries, totalEntries = archive.TotalEntries,
                truncated = archive.Truncated, meta = result.Meta });
        if (result.Media is { } media)
            return Ok(new { kind = result.Kind, meta = new { mediaType = media.MimeType.Split('/')[0],
                mimeType = media.MimeType, size = result.Meta!.Size } });
        if (result.Kind == "office")
            return Ok(new { kind = result.Kind, content = result.Content, language = result.Language,
                truncated = result.Truncated, meta = result.Meta });

        return Ok(new { kind = result.Kind, content = result.Content, language = result.Language });
    }

    private int DownloadLimit => int.TryParse(configuration?["Deliverables:MaxDownloadMiB"], out var mib) && mib > 0
        ? Math.Min(mib, 1024) * 1024 * 1024 : DeliverableLimits.MaxDownloadBytes;

    [HttpPost("download-ticket")]
    [RequireWorkspaceAccess(WorkspaceAccessPolicy.ReadOnly)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> DownloadTicket(string workspaceId, [FromBody] DownloadTicketRequest request,
        [FromServices] PuddingDataPaths paths, [FromServices] WorkspaceDownloadTickets tickets, CancellationToken ct)
    {
        if (ChatOwner.Authenticated(User) is not { } actor ||
            User.FindFirstValue(JwtTokenFactory.VersionClaim) is not { Length: > 0 } version)
            return Unauthorized();
        if (request.Disposition is not (null or "inline" or "attachment") ||
            (request.RootId != null && string.IsNullOrWhiteSpace(request.RootId)))
            return BadRequest(new { message = "下载参数无效，请重新选择文件" });

        var workspace = await db.Workspaces.AsNoTracking().Where(w => w.WorkspaceId == workspaceId && w.IsEnabled)
            .Select(w => new { w.ProjectBasePath }).SingleOrDefaultAsync(ct);
        if (workspace == null) return NotFound();
        var (file, error) = await DeliverablePathResolver.OpenFileAsync(paths, pathValidator, workspaceId,
            workspace.ProjectBasePath, request.Path, ct, request.RootId);
        if (file == null) return Fail(error!.ErrorCode, error.Message, workspaceId, null);
        await using var stream = file.Stream;
        if (file.Length > DownloadLimit)
            return Fail(DocumentPreviewErrorCodes.TooLarge, "文件超过下载上限，请选择较小的文件", workspaceId, null);

        string? mime;
        try
        {
            mime = request.Disposition == "inline" ? await DeliverablePreview.InlineMimeAsync(file, ct) : null;
        }
        catch (IOException)
        {
            return Fail(DocumentPreviewErrorCodes.NotFound, "文件无法读取，请刷新文件列表", workspaceId, null);
        }
        var disposition = mime == null ? "attachment" : "inline";
        var media = mime != null && DeliverableMediaCatalog.Classify(file.DisplayName).Kind == "media";
        var ticket = tickets.Issue(actor, version, workspaceId, request.Path!, request.RootId, disposition, file, media);
        if (ticket == null) return StatusCode(429, new { message = "当前下载请求过多，请稍后重试" });
        return Ok(new { ticket, expiresIn = WorkspaceDownloadTickets.LifetimeSeconds, disposition });
    }

    [HttpGet("download")]
    [AcceptDownloadTicket]
    public async Task<IActionResult> Download(
        string workspaceId, [FromQuery] string? path, [FromQuery] string? rootId, [FromQuery] string? disposition,
        [FromServices] PuddingDataPaths paths, CancellationToken ct)
    {
        var start = Stopwatch.GetTimestamp();
        var actor = ChatOwner.Authenticated(User);
        var grant = HttpContext.Features.Get<DownloadGrant>();
        if (Request.Query.ContainsKey("ticket"))
        {
            Response.Headers["Referrer-Policy"] = "no-referrer";
            if (grant == null || actor != grant.Actor || workspaceId != grant.Workspace) return Unauthorized();
            (path, rootId, disposition) = (grant.Path, grant.RootId, grant.Disposition);
        }
        var audit = loggerFactory?.CreateLogger("PuddingPlatform.Audit.Deliverables") ?? logger;
        void Log(string action, string outcome, string? code, long length = 0, string? name = null) =>
            audit.LogInformation("{Action} {ActorId} {WorkspaceId} {TargetSummary} {TotalBytes} {Outcome} {ErrorCode} {DurationMs}",
                action, actor, workspaceId, name, length, outcome, code, Stopwatch.GetElapsedTime(start).TotalMilliseconds);

        IActionResult Reject(string code, string message)
        {
            Log("file.download", code == DocumentPreviewErrorCodes.TooLarge ? "too_large" : "rejected", code);
            return Fail(code, message, workspaceId, grant == null ? path : null);
        }

        foreach (var key in new[] { "path", "rootId", "disposition" })
            if (Request.Query.TryGetValue(key, out var value) &&
                (value.Count != 1 || string.IsNullOrWhiteSpace(value[0])))
                return Reject(WorkspaceErrorCodes.RequestInvalid, "下载参数无效，请重新选择文件");
        if (disposition is not (null or "inline" or "attachment"))
            return Reject(WorkspaceErrorCodes.RequestInvalid, "下载方式无效，请重新选择文件");

        var workspace = await db.Workspaces.AsNoTracking()
            .Where(w => w.WorkspaceId == workspaceId && w.IsEnabled)
            .Select(w => new { w.WorkspaceId, w.ProjectBasePath })
            .SingleOrDefaultAsync(ct);
        if (workspace == null) return Reject(DocumentPreviewErrorCodes.NotFound, "文件不存在或不可访问");

        var (file, error) = await DeliverablePathResolver.OpenFileAsync(paths, pathValidator,
            workspace.WorkspaceId, workspace.ProjectBasePath, path, ct, rootId);
        if (file == null) return Reject(error!.ErrorCode, error.Message);

        var transferred = false;
        try
        {
            if (grant != null && !grant.Matches(file))
                return Reject(WorkspaceErrorCodes.VersionConflict, "文件已变更，请重新获取下载链接");
            var limit = DownloadLimit;
            if (file.Length > limit)
                return Reject(DocumentPreviewErrorCodes.TooLarge,
                    $"文件超过 {limit / 1024 / 1024} MiB 下载上限，请选择较小的文件");
            var mime = disposition == "inline" ? await DeliverablePreview.InlineMimeAsync(file, ct) : null;
            var header = new ContentDispositionHeaderValue(mime == null ? "attachment" : "inline");
            header.SetHttpFileName(file.DisplayName);
            Response.GetTypedHeaders().ContentDisposition = header;
            Response.Headers.XContentTypeOptions = "nosniff";
            Response.Headers.CacheControl = "private, no-store";
            var result = new FileStreamResult(file.Stream, mime ?? "application/octet-stream")
            {
                LastModified = file.LastWriteTimeUtc,
                EnableRangeProcessing = true
            };
            Response.OnCompleted(() =>
            {
                var status = Response.StatusCode;
                Log(mime == null ? "file.download" : "file.inline",
                    ct.IsCancellationRequested ? "aborted" : status >= 400 ? "rejected" : "ok",
                    status >= 400 ? $"http.{status}" : null, file.Length, file.DisplayName);
                return Task.CompletedTask;
            });
            transferred = true; // MVC disposes the stream, including on a failed range or client disconnect.
            return result;
        }
        catch (IOException)
        {
            return Reject(DocumentPreviewErrorCodes.NotFound, "文件无法读取，请刷新文件列表");
        }
        finally
        {
            if (!transferred) await file.Stream.DisposeAsync();
        }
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

    private ObjectResult Fail(string errorCode, string message, string workspaceId, string? path, PreviewFileMetadata? meta = null)
    {
        var status = errorCode switch
        {
            DocumentPreviewErrorCodes.RootUnavailable => StatusCodes.Status503ServiceUnavailable,
            DocumentPreviewErrorCodes.TooLarge => StatusCodes.Status413PayloadTooLarge,
            DocumentPreviewErrorCodes.UnsupportedType => StatusCodes.Status415UnsupportedMediaType,
            DocumentPreviewErrorCodes.InvalidPath or WorkspaceErrorCodes.RequestInvalid => StatusCodes.Status400BadRequest,
            WorkspaceErrorCodes.VersionConflict => StatusCodes.Status409Conflict,
            _ => StatusCodes.Status404NotFound,
        };

        if (status == StatusCodes.Status415UnsupportedMediaType && meta != null)
            return StatusCode(status, new { errorCode, message, path, fileName = meta.FileName, size = meta.Size,
                lastModifiedUtc = meta.LastModifiedUtc, downloadable = true });
        return StatusCode(status, new { errorCode, message, path });
    }
}
