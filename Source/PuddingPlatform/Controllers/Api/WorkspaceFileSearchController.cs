using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Configuration;
using PuddingPlatform.Data;
using PuddingPlatform.Services;

namespace PuddingPlatform.Controllers.Api;

[Authorize]
[WorkspaceEvidenceAccess(readOnly: true)]
[ApiController]
[Route("api/workspaces/{workspaceId}/files")]
public sealed class WorkspaceFileSearchController(
    PlatformDbContext db, PuddingDataPaths paths, WorkspacePathValidator validator) : ControllerBase
{
    [HttpGet("quick-find")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Find(string workspaceId, [FromQuery] string? q, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(q) || q.Length > 256) return BadRequest();
        var workspace = await db.Workspaces.AsNoTracking()
            .Where(w => w.WorkspaceId == workspaceId)
            .Select(w => new { w.WorkspaceId, w.ProjectBasePath })
            .SingleOrDefaultAsync(ct);
        if (workspace is null) return NotFound();

        var result = DeliverablePreview.FindFiles(paths, validator, workspace.WorkspaceId,
            workspace.ProjectBasePath, q.Trim().Replace('\\', '/'), ct);
        return result is null ? StatusCode(StatusCodes.Status503ServiceUnavailable) : Ok(result);
    }
}
