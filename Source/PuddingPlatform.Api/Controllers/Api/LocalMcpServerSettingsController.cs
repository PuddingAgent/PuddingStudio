using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PuddingMcpHub;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;

namespace PuddingPlatform.Controllers.Api;

/// <summary>
/// Workspace managers can inspect the MCP listener locally. Only a local platform admin
/// may change the host-wide bind address and port.
/// </summary>
[ApiController]
[Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("api/workspaces/{workspaceId}/mcp-server-settings")]
public sealed class LocalMcpServerSettingsController(IWorkspaceAccessQueries db, ILocalHubSettings settings) : ControllerBase
{
    public sealed record EndpointRequest(int Port, string? BindAddress = null);

    [HttpGet]
    public Task<IActionResult> Get(string workspaceId, CancellationToken ct) =>
        Manage(workspaceId, _ => Task.FromResult<IActionResult>(Ok(settings.Read())), ct);

    [HttpPut]
    public Task<IActionResult> Put(string workspaceId, [FromBody] EndpointRequest request, CancellationToken ct) =>
        Manage(workspaceId, async userType =>
        {
            if (userType != UserType.Admin)
                return Problem(title: "只有系统管理员可以修改 MCP 监听设置", statusCode: StatusCodes.Status403Forbidden);
            if (request is null) return Problem(title: "缺少请求体", statusCode: StatusCodes.Status400BadRequest);
            try
            {
                return Ok(await settings.UpdateEndpointAsync(request.Port, request.BindAddress, ct));
            }
            catch (ArgumentOutOfRangeException ex)
            {
                return Problem(title: "监听设置无效", detail: ex.ParamName == "bindAddress"
                    ? "监听 IP 请选择 127.0.0.1 或 0.0.0.0。" : "端口必须在 1–65535 之间。",
                    statusCode: StatusCodes.Status400BadRequest);
            }
            catch (JsonException)
            {
                return Problem(title: "本机配置格式有误", detail: "请联系管理员修复本机配置后重试。",
                    statusCode: StatusCodes.Status422UnprocessableEntity);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Problem(title: "无法保存本机配置", detail: "请检查配置文件是否被占用或缺少写入权限，然后重试。",
                    statusCode: StatusCodes.Status409Conflict);
            }
            catch (InvalidOperationException ex)
            {
                return Problem(title: "无法更新监听设置", detail: ex.Message, statusCode: StatusCodes.Status409Conflict);
            }
        }, ct);

    private async Task<IActionResult> Manage(string ws, Func<UserType, Task<IActionResult>> run, CancellationToken ct)
    {
        var actor = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub");
        if (ApiSurfacePolicy.IsExternalOrProxiedRequest(HttpContext) || actor == null ||
            await WorkspaceAccessQuery.FindUserTypeAsync(db, ws, actor, WorkspaceAccessPolicy.Manage, ct) is not { } userType ||
            !await db.Workspaces.AnyAsync(w => w.WorkspaceId == ws && !w.IsFrozen, ct))
            return Forbid();
        return await run(userType);
    }
}
