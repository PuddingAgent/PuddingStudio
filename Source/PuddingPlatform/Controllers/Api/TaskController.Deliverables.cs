using System.Diagnostics;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;
using PuddingCode.Configuration;
using PuddingCode.Tasks;
using PuddingDeliverables;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatform.Controllers.Api;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TaskDeliverableArchiveRequest(string? Scope = null, string[]? ItemIds = null,
    bool IncludeTextSummary = false);

// Global workspace authorization can short-circuit before action filters. Hide resource existence in both cases.
internal sealed class HideDeliverableAccessDeniedAttribute : Attribute, IAlwaysRunResultFilter
{
    public void OnResultExecuting(ResultExecutingContext context)
    {
        if (context.Result is ObjectResult { StatusCode: StatusCodes.Status403Forbidden })
            context.Result = new NotFoundResult();
    }

    public void OnResultExecuted(ResultExecutedContext context) { }
}

// TaskController has a controller-wide write check for every POST. MVC runs both class and method
// filters, so give this read-only group its own controller while keeping the same task URLs.
[ApiController]
[Authorize]
[HideDeliverableAccessDenied]
[Route("api/workspaces/{workspaceId}/tasks/{taskId}/deliverables")]
public sealed class TaskDeliverablesController(IDbContextFactory<PlatformDbContext> factory,
    PuddingDataPaths paths, WorkspacePathValidator validator, ILoggerFactory logs) : ControllerBase
{
    private readonly TaskDeliverableManifestService _manifests = new(factory, paths, validator);

    [HttpGet("manifest")]
    [WorkspaceEvidenceAccess(readOnly: true)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Manifest(string workspaceId, string taskId, [FromQuery] string? scope,
        CancellationToken ct)
    {
        if (ChatOwner.Authenticated(User) is not { } actor) return NotFound();
        if (scope is not (null or "latest" or "all") || Request.Query["scope"].Count > 1)
            return BadRequest(new { message = "请选择最新交付或全部历史。" });
        try
        {
            var result = await _manifests.ReadAsync(workspaceId, taskId, actor, User.IsInRole("admin"), scope ?? "latest", ct);
            return result == null ? NotFound() : Ok(result.Manifest);
        }
        catch (TaskStoreException ex) when (ex.ErrorCode == TaskErrorCode.TaskNotFound) { return NotFound(); }
    }

    [HttpPost("archive")]
    [RequireWorkspaceAccess(WorkspaceAccessPolicy.ReadOnly)]
    [WorkspaceEvidenceAccess(readOnly: true)]
    public async Task<IActionResult> Archive(string workspaceId, string taskId,
        [FromBody] TaskDeliverableArchiveRequest request, CancellationToken ct)
    {
        if (ChatOwner.Authenticated(User) is not { } actor) return NotFound();
        var start = Stopwatch.GetTimestamp();
        var audit = logs.CreateLogger("PuddingPlatform.Audit.Deliverables");
        TaskDeliverableArchiveService? archive = null;
        void Log(string outcome, string? code) =>
            audit.LogInformation("{Action} {ActorId} {WorkspaceId} {TaskId} {TargetSummary} {TotalBytes} {Outcome} {ErrorCode} {DurationMs}",
                "task.archive", actor, workspaceId, taskId, archive?.Count ?? 0, archive?.TotalBytes ?? 0,
                outcome, code, Stopwatch.GetElapsedTime(start).TotalMilliseconds);

        IActionResult Reject(int status, string errorCode, string message)
        {
            if (Response.HasStarted)
            {
                Log("aborted", errorCode);
                HttpContext.Abort();
                return new EmptyResult();
            }
            Response.Clear();
            Log(status == 413 ? "too_large" : "rejected", errorCode);
            return StatusCode(status, new { errorCode, message });
        }

        IActionResult EmptyArchive() => Reject(404, "documents.archive_empty", "没有可打包的文件，请刷新交付物后重新选择。");
        if (request.Scope is not (null or "latest" or "all") || request.ItemIds?.Any(string.IsNullOrWhiteSpace) == true)
            return Reject(400, "documents.archive_invalid", "请刷新交付物后重新选择。");
        using var slot = TaskDeliverableArchiveService.TryAcquire(actor);
        if (slot == null) return Reject(429, "documents.archive_busy", "正在打包其他交付物，请稍后重试。");

        try
        {
            var result = await _manifests.ReadAsync(workspaceId, taskId, actor, User.IsInRole("admin"),
                request.Scope ?? "latest", ct);
            if (result == null) return EmptyArchive();
            await using var db = await factory.CreateDbContextAsync(ct);
            archive = new(db, result.Workspace);
            await archive.PlanAsync(result.Manifest, request.ItemIds, request.IncludeTextSummary, ct);
            if (archive.Count == 0) return EmptyArchive();

            var disposition = new ContentDispositionHeaderValue("attachment");
            disposition.SetHttpFileName($"task-{result.Workspace.DisplayKey}-deliverables.zip");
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
            return Reject(413, "documents.archive_limit_exceeded",
                "打包最多支持 500 个文件、8 层目录和 200 MiB。请缩短路径或分批下载。");
        }
        catch (TaskStoreException ex) when (ex.ErrorCode == TaskErrorCode.TaskNotFound) { return EmptyArchive(); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return EmptyArchive();
        }
        catch
        {
            Log("aborted", ct.IsCancellationRequested ? "cancelled" : "archive_failed");
            if (Response.HasStarted) HttpContext.Abort();
            throw;
        }
    }
}
