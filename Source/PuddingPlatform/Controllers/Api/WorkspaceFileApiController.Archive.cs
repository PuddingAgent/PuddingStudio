using System.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;
using PuddingCode.Configuration;
using PuddingDeliverables;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Tasks;
using PuddingWorkspace.Contracts;

namespace PuddingPlatform.Controllers.Api;

public sealed partial class WorkspaceFileApiController
{
    [HttpGet("archive")]
    public async Task<IActionResult> Archive(string workspaceId, [FromQuery] string? path,
        [FromQuery] string? rootId, [FromServices] PuddingDataPaths paths, CancellationToken ct)
    {
        if (ChatOwner.Authenticated(User) is not { } actor) return Unauthorized();
        var start = Stopwatch.GetTimestamp();
        var audit = loggerFactory?.CreateLogger("PuddingPlatform.Audit.Deliverables") ?? logger;
        TaskDeliverableArchiveService? archive = null;
        void Log(string outcome, string? code) =>
            audit.LogInformation("{Action} {ActorId} {WorkspaceId} {TargetSummary} {TotalBytes} {Outcome} {ErrorCode} {DurationMs}",
                "file.archive", actor, workspaceId, archive?.Count ?? 0, archive?.TotalBytes ?? 0,
                outcome, code, Stopwatch.GetElapsedTime(start).TotalMilliseconds);

        IActionResult Reject(string code, string message)
        {
            if (Response.HasStarted)
            {
                Log("aborted", code);
                HttpContext.Abort();
                return new EmptyResult();
            }
            Response.Clear();
            Log(code == DocumentPreviewErrorCodes.TooLarge ? "too_large" : "rejected", code);
            return Fail(code, message, workspaceId, null);
        }

        foreach (var key in new[] { "path", "rootId" })
            if (Request.Query.TryGetValue(key, out var value) &&
                (value.Count != 1 || string.IsNullOrWhiteSpace(value[0])))
                return Reject(WorkspaceErrorCodes.RequestInvalid, "目录参数无效，请重新选择目录");

        using var slot = TaskDeliverableArchiveService.TryAcquire(actor);
        if (slot == null)
        {
            Log("rejected", "documents.archive_busy");
            return StatusCode(429, new { errorCode = "documents.archive_busy", message = "正在打包其他文件，请稍后重试" });
        }

        try
        {
            var workspace = await db.Workspaces.AsNoTracking().Where(w => w.WorkspaceId == workspaceId && w.IsEnabled)
                .Select(w => new { w.ProjectBasePath }).SingleOrDefaultAsync(ct);
            if (workspace == null) return Reject(DocumentPreviewErrorCodes.NotFound, "工作区不可用，请刷新文件列表");

            // File tree roots are always pinned. Never fall back to the host source tree for default.
            var project = workspace.ProjectBasePath;
            var root = string.IsNullOrWhiteSpace(project) ? paths.WorkspaceRoot(workspaceId)
                : DocumentPreviewPathPolicy.ResolveWorkspaceRoot(project, pathValidator);
            if (root == null) return Reject(DocumentPreviewErrorCodes.RootUnavailable, "目录不可用，请检查工作区设置");
            rootId ??= WorkspaceFileBrowserFactory.ComputeRootId(workspaceId, root);
            var (dir, error) = await DeliverablePathResolver.ResolveDirectoryAsync(paths, pathValidator,
                workspaceId, project, path, ct, rootId);
            if (dir == null) return Reject(error!.ErrorCode, error.Message);
            archive = new(db, new DeliverableWorkspace(paths, pathValidator, workspaceId, project, workspaceId) { RootId = rootId });
            await archive.PlanDirectoryAsync(dir, ct);
            if (archive.Count == 0) return Reject("documents.archive_empty", "目录内没有可打包的文件，请重新选择目录");

            var disposition = new ContentDispositionHeaderValue("attachment");
            disposition.SetHttpFileName(Path.GetFileName(dir.FullPath) + ".zip");
            Response.GetTypedHeaders().ContentDisposition = disposition;
            Response.ContentType = "application/zip";
            Response.Headers.CacheControl = "private, no-store";
            Response.Headers.XContentTypeOptions = "nosniff";
            await archive.WriteAsync(Response.Body, ct);
            Log("ok", null);
            return new EmptyResult();
        }
        catch (DeliverableLimitException)
        {
            return Reject(DocumentPreviewErrorCodes.TooLarge,
                "打包最多支持 500 个文件、8 层目录和 200 MiB。请缩短路径或分批下载");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return Reject(DocumentPreviewErrorCodes.NotFound, "目录包含链接或无法读取的文件，请检查后重试");
        }
        catch
        {
            Log("aborted", ct.IsCancellationRequested ? "cancelled" : "archive_failed");
            if (Response.HasStarted) HttpContext.Abort();
            throw;
        }
    }
}
