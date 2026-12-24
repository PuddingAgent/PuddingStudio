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

[ApiController]
[Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("api/workspaces/{workspaceId}/mcp-bindings")]
public sealed class ExternalAgentBindingsController(PlatformDbContext db, ExternalAgentBindingStore bindings,
    ILocalHubAddress address) : ControllerBase
{
    [HttpGet]
    public Task<IActionResult> List(string workspaceId, CancellationToken ct) =>
        Manage(workspaceId, actor => Ok(bindings.List(workspaceId, actor)), ct);

    [HttpGet("{agentId}")]
    public Task<IActionResult> Get(string workspaceId, string agentId, CancellationToken ct) =>
        Manage(workspaceId, actor => Ok(Owned(workspaceId, agentId, actor)), ct);

    [HttpPost]
    public Task<IActionResult> Create(string workspaceId, BindingSettings settings, CancellationToken ct) =>
        Manage(workspaceId, actor => Ok(Issued(bindings.Create(workspaceId, actor, settings))), ct);

    [HttpPatch("{agentId}")]
    public Task<IActionResult> Update(string workspaceId, string agentId, BindingSettings settings, CancellationToken ct) =>
        Manage(workspaceId, actor => Ok(bindings.Update(workspaceId, actor, agentId, settings)), ct);

    [HttpPost("{agentId}/reset")]
    public Task<IActionResult> Reset(string workspaceId, string agentId, CancellationToken ct) =>
        Manage(workspaceId, actor => Ok(Issued(bindings.Reset(workspaceId, actor, agentId))), ct);

    [HttpPost("{agentId}/revoke")]
    public Task<IActionResult> Revoke(string workspaceId, string agentId, CancellationToken ct) =>
        Manage(workspaceId, actor => Ok(bindings.Revoke(workspaceId, actor, agentId)), ct);

    [HttpDelete("{agentId}")]
    public Task<IActionResult> Delete(string workspaceId, string agentId, CancellationToken ct) =>
        ManageAsync(workspaceId, async actor =>
        {
            var binding = Owned(workspaceId, agentId, actor);
            if (await db.TaskComments.AnyAsync(c => c.WorkspaceId == workspaceId &&
                    c.AuthorKind == TaskCommentAuthorKind.Agent && c.AuthorId == agentId, ct))
            {
                // Keep only public attribution. Never retain the binding or its grants with the discussion.
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO task_mcp_authors(workspace_id, agent_id, display_name)
                    VALUES ({workspaceId}, {agentId}, {binding.DisplayName})
                    ON CONFLICT(workspace_id, agent_id) DO UPDATE SET display_name = excluded.display_name
                    """, ct);
            }
            bindings.Remove(workspaceId, actor, agentId);
            return NoContent();
        }, ct);

    [HttpGet("{agentId}/connection")]
    public Task<IActionResult> Connection(string workspaceId, string agentId, CancellationToken ct) =>
        Manage(workspaceId, actor => Ok(Owned(workspaceId, agentId, actor).DescribeConnection(address.BaseAddress)), ct);

    private ExternalAgentBinding Owned(string ws, string id, string actor) =>
        bindings.Find(ws, id) is { } b && b.ActorId == actor ? b : throw new KeyNotFoundException();

    private object Issued(BindingIssue issue) =>
        new { issue.Binding, issue.TokenOnce, connection = issue.Binding.DescribeConnection(address.BaseAddress) };

    private Task<IActionResult> Manage(string ws, Func<string, IActionResult> run, CancellationToken ct) =>
        ManageAsync(ws, actor => Task.FromResult(run(actor)), ct);

    private async Task<IActionResult> ManageAsync(string ws, Func<string, Task<IActionResult>> run, CancellationToken ct)
    {
        var actor = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub");
        if (HttpContext.Connection.RemoteIpAddress is not { } ip || !IPAddress.IsLoopback(ip) || actor == null ||
            await WorkspaceAccessQuery.FindUserTypeAsync(db, ws, actor, WorkspaceAccessPolicy.Manage, ct) == null ||
            !await db.Workspaces.AnyAsync(w => w.WorkspaceId == ws && !w.IsFrozen, ct))
            return Forbid();
        try { return await run(actor); }
        catch (KeyNotFoundException) { return NotFound(); }
        catch (ArgumentException) { return BadRequest("请检查智能体名称、权限组和消息额度。"); }
    }
}
