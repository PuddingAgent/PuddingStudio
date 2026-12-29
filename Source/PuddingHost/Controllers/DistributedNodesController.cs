using LibGit2Sharp;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Runtime;
using PuddingExecution.Contracts;
using PuddingNode.Control;
using PuddingPlatform.Data;
using PuddingPlatform.Services;

namespace PuddingAgent.Controllers;

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
[Route("api/workspaces/{workspaceId}/nodes")]
public sealed class DistributedNodesController(NodeControl? nodes = null, NodeEndpoint? endpoint = null) : ControllerBase
{
    public sealed record NameRequest(string Name);
    public sealed record DrainRequest(bool Draining);
    public sealed record BindingRequest(string NodeBinding);
    public sealed record OverrideRequest(string? NodeOverride);

    [HttpGet]
    public IActionResult List(string workspaceId) => Ok(new
    {
        enabled = nodes != null, local = "local", nodes = nodes?.List(workspaceId) ?? []
    });

    [Authorize(Roles = "admin")]
    [HttpPost("pair")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public IActionResult Pair(string workspaceId)
    {
        if (nodes == null || endpoint == null) return NotFound();
        var invite = nodes.Invite(workspaceId);
        return Ok(new { joinCommand = endpoint.JoinCommand(invite.Token), invite.ExpiresAt });
    }

    [Authorize(Roles = "admin")]
    [HttpPut("{nodeId:guid}/name")]
    public IActionResult Rename(string workspaceId, Guid nodeId, NameRequest request) =>
        Change(control => control.Rename(workspaceId, new(nodeId), request.Name));

    [Authorize(Roles = "admin")]
    [HttpPut("{nodeId:guid}/drain")]
    public IActionResult Drain(string workspaceId, Guid nodeId, DrainRequest request) =>
        Change(control => control.Drain(workspaceId, new(nodeId), request.Draining));

    [Authorize(Roles = "admin")]
    [HttpPost("{nodeId:guid}/revoke")]
    public IActionResult Revoke(string workspaceId, Guid nodeId) =>
        Change(control => control.Revoke(workspaceId, new(nodeId)));

    [Authorize(Roles = "admin")]
    [HttpPut("agents/{agentId}")]
    public async Task<IActionResult> Bind(string workspaceId, string agentId, BindingRequest request,
        [FromServices] WorkspaceAgentFileService agents, [FromServices] IWorkspaceProjectRootResolver roots,
        CancellationToken ct)
    {
        if (nodes == null || await agents.GetAgentAsync(workspaceId, agentId, ct) is not { IsFrozen: false })
            return NotFound();
        try
        {
            var target = request.NodeBinding == "local" ? null : Parse(request.NodeBinding);
            await nodes.RebindAsync(workspaceId, agentId, target,
                _ => Task.FromResult(IsClean(roots.ResolveProjectRoot(workspaceId))), ct);
            return NoContent();
        }
        catch (NodeUnavailableException ex) { return Conflict(new { message = ex.Message }); }
        catch (ArgumentException ex) { return BadRequest(new { message = ex.Message }); }
    }

    private static bool IsClean(string root)
    {
        try
        {
            var git = Repository.Discover(root);
            if (git == null) return false;
            using var repo = new Repository(git);
            return !repo.RetrieveStatus(new StatusOptions { IncludeUntracked = true }).IsDirty;
        }
        catch (Exception ex) when (ex is LibGit2SharpException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    [Authorize(Roles = "admin")]
    [HttpPut("tasks/{taskId}")]
    public async Task<IActionResult> Override(string workspaceId, string taskId, OverrideRequest request,
        [FromServices] PlatformDbContext db, CancellationToken ct)
    {
        if (nodes == null) return NotFound();
        var task = await db.WorkspaceTasks.AsNoTracking().SingleOrDefaultAsync(
            t => t.WorkspaceId == workspaceId && t.TaskId == taskId, ct);
        if (task == null) return NotFound();
        var agent = task.ActiveAssignmentId == null ? task.PreferredAgentId :
            await db.TaskAssignmentAttempts.Where(a => a.WorkspaceId == workspaceId && a.TaskId == taskId &&
                a.AttemptId == task.ActiveAssignmentId).Select(a => a.AgentId).SingleOrDefaultAsync(ct);
        return Change(control => control.SetTaskOverride(workspaceId, taskId, agent ?? "unassigned:" + taskId,
            request.NodeOverride == null ? null : Parse(request.NodeOverride)));
    }

    private static NodeId Parse(string value) => Guid.TryParse(value, out var id) && id != Guid.Empty
        ? new(id) : throw new ArgumentException("请选择有效的工作节点。");

    private IActionResult Change(Action<NodeControl> change)
    {
        if (nodes == null) return NotFound();
        try { change(nodes); return NoContent(); }
        catch (NodeUnavailableException ex) { return Conflict(new { message = ex.Message }); }
        catch (ArgumentException ex) { return BadRequest(new { message = ex.Message }); }
    }
}
