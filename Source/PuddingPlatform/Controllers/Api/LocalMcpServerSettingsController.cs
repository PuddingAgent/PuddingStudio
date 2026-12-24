using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PuddingMcpHub;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;

namespace PuddingPlatform.Controllers.Api;

/// <summary>
/// Fixed loopback port of the local MCP listener. The listener is host-wide, but the route is
/// workspace scoped so it reuses the same Manage-only, loopback-only guard as the binding endpoints.
/// </summary>
[ApiController]
[Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("api/workspaces/{workspaceId}/mcp-server-settings")]
public sealed class LocalMcpServerSettingsController(PlatformDbContext db, ILocalHubSettings settings) : ControllerBase
{
    public sealed record PortRequest(int Port);

    [HttpGet]
    public Task<IActionResult> Get(string workspaceId, CancellationToken ct) =>
        Manage(workspaceId, () => Task.FromResult<IActionResult>(Ok(settings.Read())), ct);

    [HttpPut]
    public Task<IActionResult> Put(string workspaceId, [FromBody] PortRequest request, CancellationToken ct) =>
        Manage(workspaceId, async () =>
        {
            if (request is null) return Problem(title: "缺少请求体", statusCode: StatusCodes.Status400BadRequest);
            try
            {
                return Ok(await settings.UpdatePortAsync(request.Port, ct));
            }
            catch (ArgumentOutOfRangeException ex)
            {
                return Problem(title: "端口不合法", detail: ex.Message, statusCode: StatusCodes.Status400BadRequest);
            }
            catch (InvalidOperationException ex)
            {
                return Problem(title: "端口无法监听", detail: ex.Message, statusCode: StatusCodes.Status409Conflict);
            }
        }, ct);

    private async Task<IActionResult> Manage(string ws, Func<Task<IActionResult>> run, CancellationToken ct)
    {
        var actor = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub");
        if (HttpContext.Connection.RemoteIpAddress is not { } ip || !IPAddress.IsLoopback(ip) || actor == null ||
            await WorkspaceAccessQuery.FindUserTypeAsync(db, ws, actor, WorkspaceAccessPolicy.Manage, ct) == null ||
            !await db.Workspaces.AnyAsync(w => w.WorkspaceId == ws && !w.IsFrozen, ct))
            return Forbid();
        return await run();
    }
}
