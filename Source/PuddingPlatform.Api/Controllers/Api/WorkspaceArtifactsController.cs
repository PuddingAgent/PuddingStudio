using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Net.Http.Headers;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.ReleaseCenter;
using QRCoder;

namespace PuddingPlatform.Controllers.Api;

[AttributeUsage(AttributeTargets.Class)]
internal sealed class ArtifactErrorsAttribute : ExceptionFilterAttribute
{
    public override void OnException(ExceptionContext context)
    {
        if (context.Exception is ArtifactException error)
            context.Result = new ObjectResult(new { message = error.Message }) { StatusCode = error.Status };
    }
}

[ApiController, Authorize, ArtifactErrors]
[Route("api/workspaces/{workspaceId}")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class WorkspaceArtifactsController(ArtifactCatalog catalog, ArtifactStorage storage) : ControllerBase
{
    private Task<ArtifactAccess> Access(string workspaceId, CancellationToken ct) =>
        catalog.AccessAsync(workspaceId, ChatOwner.Authenticated(User) ?? throw ArtifactException.Denied(), ct);

    [HttpPost("artifacts"), ArtifactMultipart, RequestSizeLimit(ArtifactStorage.MaxBytes + 1024 * 1024)]
    [RequireWorkspaceAccess(WorkspaceAccessPolicy.Write)]
    public async Task<IActionResult> Upload(string workspaceId, CancellationToken ct)
    {
        var user = await Access(workspaceId, ct);
        var file = await ArtifactMultipartAttribute.UploadAsync(Request, user, catalog, ct);
        return CreatedAtAction(nameof(Detail), new { workspaceId, file.ArtifactId }, file);
    }

    [HttpGet("artifacts")]
    public async Task<IActionResult> List(string workspaceId, [FromQuery] ArtifactFilter filter, CancellationToken ct)
    {
        var (items, total) = await catalog.ListAsync(await Access(workspaceId, ct), filter, ct);
        return Ok(new { items, total, filter.Page, filter.PageSize });
    }

    [HttpGet("artifacts/{artifactId}")]
    public async Task<IActionResult> Detail(string workspaceId, string artifactId, CancellationToken ct) =>
        Ok(await catalog.GetAsync(await Access(workspaceId, ct), artifactId, ct));

    [HttpDelete("artifacts/{artifactId}"), RequireWorkspaceAccess(WorkspaceAccessPolicy.Write)]
    public async Task<IActionResult> Delete(string workspaceId, string artifactId, CancellationToken ct)
    {
        await catalog.DeleteAsync(await Access(workspaceId, ct), artifactId, ct);
        return NoContent();
    }

    [HttpGet("artifacts/{artifactId}/download")]
    public async Task<IActionResult> Download(string workspaceId, string artifactId, CancellationToken ct)
    {
        var file = await catalog.GetAsync(await Access(workspaceId, ct), artifactId, ct);
        return Attachment(file, storage.Open(file));
    }

    private FileStreamResult Attachment(ArtifactFile file, Stream stream)
    {
        Response.Headers.XContentTypeOptions = "nosniff";
        return File(stream, file.ContentType, file.Name, file.CreatedAtUtc,
            new EntityTagHeaderValue($"\"{file.Sha256}\""), enableRangeProcessing: true);
    }

    private string DownloadPath(ArtifactFile file) =>
        $"/api/workspaces/{Uri.EscapeDataString(file.WorkspaceId)}/artifacts/{file.ArtifactId}/download";

    private string Absolute(string path) =>
        UriHelper.BuildAbsolute(Request.Scheme, Request.Host, Request.PathBase, PathString.FromUriComponent(path));

    private static byte[] Qr(string url) => PngByteQRCodeHelper.GetQRCode(url, QRCodeGenerator.ECCLevel.M, 6);

    [HttpGet("artifacts/{artifactId}/qr")]
    public async Task<IActionResult> ApkQr(string workspaceId, string artifactId, CancellationToken ct)
    {
        var file = await catalog.GetAsync(await Access(workspaceId, ct), artifactId, ct);
        if (!file.Name.EndsWith(".apk", StringComparison.OrdinalIgnoreCase))
            throw ArtifactException.Invalid("请先选择 Android 安装包。");
        return File(Qr(Absolute(DownloadPath(file))), "image/png");
    }

    [HttpPost("artifacts/{artifactId}/share-links"), RequireWorkspaceAccess(WorkspaceAccessPolicy.Manage)]
    public async Task<IActionResult> Share(string workspaceId, string artifactId, CreateArtifactShare input, CancellationToken ct)
    {
        var (link, token) = await catalog.ShareAsync(await Access(workspaceId, ct), artifactId, input, ct);
        var url = Absolute($"/api/public/artifacts/{link.ShareId}") + "?t=" + token;
        return Ok(new { link.ShareId, link.ExpiresAtUtc, link.MaxDownloads, url,
            qrCode = "data:image/png;base64," + Convert.ToBase64String(Qr(url)) });
    }

    [HttpDelete("artifacts/{artifactId}/share-links/{shareId}"), RequireWorkspaceAccess(WorkspaceAccessPolicy.Manage)]
    public async Task<IActionResult> Revoke(string workspaceId, string artifactId, string shareId, CancellationToken ct)
    {
        await catalog.RevokeAsync(await Access(workspaceId, ct), artifactId, shareId, ct);
        return NoContent();
    }

    [AllowAnonymous, HttpGet("/api/public/artifacts/{shareId}")]
    public async Task<IActionResult> PublicDownload(string shareId, [FromQuery] string? t, CancellationToken ct)
    {
        var (file, body) = await catalog.RedeemAsync(shareId, t, ct);
        Response.Headers["Referrer-Policy"] = "no-referrer";
        return Attachment(file, body);
    }

    [HttpPost("releases"), RequireWorkspaceAccess(WorkspaceAccessPolicy.Write)]
    public async Task<IActionResult> Create(string workspaceId, CreateArtifactRelease input, CancellationToken ct)
    {
        var release = await catalog.CreateAsync(await Access(workspaceId, ct), input, ct);
        return CreatedAtAction(nameof(Release), new { workspaceId, release.ReleaseId }, release);
    }

    [HttpPost("releases/{releaseId}/publish"), RequireWorkspaceAccess(WorkspaceAccessPolicy.Write)]
    public async Task<IActionResult> Publish(string workspaceId, string releaseId, CancellationToken ct) =>
        Ok(await catalog.PublishAsync(await Access(workspaceId, ct), releaseId, ct));

    [HttpGet("releases")]
    public async Task<IActionResult> Releases(string workspaceId, CancellationToken ct, int page = 1, int pageSize = 30)
    {
        var (items, total) = await catalog.ReleasesAsync(await Access(workspaceId, ct), page, pageSize, ct);
        return Ok(new { items, total, page, pageSize });
    }

    [HttpGet("releases/{releaseId}")]
    public async Task<IActionResult> Release(string workspaceId, string releaseId, CancellationToken ct)
    {
        var user = await Access(workspaceId, ct);
        var release = await catalog.ReleaseAsync(user, releaseId, ct);
        var artifacts = await catalog.ReleaseFilesAsync(user, releaseId, ct);
        var apks = artifacts.Where(f => f.Name.EndsWith(".apk", StringComparison.OrdinalIgnoreCase)).Select(f => new
        {
            f.ArtifactId, downloadUrl = Absolute(DownloadPath(f)),
            qrUrl = Absolute(DownloadPath(f)[..^"download".Length] + "qr")
        });
        return Ok(new { release, artifacts, apks });
    }

    // The issue endpoint owns triage and dispatch. Only supply server-verified version references.
    [HttpGet("releases/{releaseId}/issue-prefill")]
    public async Task<IActionResult> IssuePrefill(string workspaceId, string releaseId, [FromQuery] string? artifactId,
        CancellationToken ct)
    {
        var user = await Access(workspaceId, ct);
        if (!user.Report) throw ArtifactException.Denied();
        var release = await catalog.ReleaseAsync(user, releaseId, ct);
        if (release.PublishedAtUtc == null) throw ArtifactException.Missing();
        var files = await catalog.ReleaseFilesAsync(user, releaseId, ct);
        var file = artifactId == null ? files.FirstOrDefault() :
            files.SingleOrDefault(x => x.ArtifactId == artifactId) ?? throw ArtifactException.Missing();
        return Ok(new
        {
            issueUrl = $"{Request.PathBase}/api/workspaces/{Uri.EscapeDataString(workspaceId)}/issues",
            workItemKind = "issue", foundInReleaseId = releaseId, foundInArtifactId = file?.ArtifactId,
            commitSha = file?.CommitSha, release.Tag, version = file?.Version
        });
    }
}
