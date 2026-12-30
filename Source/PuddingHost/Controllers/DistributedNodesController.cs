using System.Security.Claims;
using LibGit2Sharp;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingExecution.Contracts;
using PuddingNode.Control;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace PuddingAgent.Controllers;

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
[Route("api/workspaces/{workspaceId}/nodes")]
public sealed class DistributedNodesController(ILogger<DistributedNodesController> logger,
    NodeControl? nodes = null, NodeEndpoint? endpoint = null) : ControllerBase, IAsyncActionFilter
{
    public sealed record NameRequest(string Name);
    public sealed record DrainRequest(bool Draining);
    public sealed record BindingRequest(string NodeBinding, bool Force = false);
    public sealed record OverrideRequest(string? NodeOverride);
    private NodeOperationView? _cancelTarget;

    // Capture the source under the control lock. After success the binding no longer exists.
    private ForceUnbindResult? _forceUnbind;

    private string? ActorId
    {
        get
        {
            var subjects = User.Identities.Where(i => i.IsAuthenticated).SelectMany(i => i.Claims)
                .Where(c => c.Type is ClaimTypes.NameIdentifier or "sub").Select(c => c.Value)
                .Distinct(StringComparer.Ordinal).Take(2).ToArray();
            return subjects is [var id] && !string.IsNullOrWhiteSpace(id) ? id : null;
        }
    }

    [HttpGet]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> List(string workspaceId, [FromServices] PlatformDbContext db, CancellationToken ct)
    {
        if (ActorId is not { } actor) return StatusCode(StatusCodes.Status403Forbidden);
        var admin = User.IsInRole("admin");
        // Team/company sharing alone does not grant access to the node inventory.
        var allowed = admin
            ? await CanManageAsync(db, workspaceId, ct)
            : await db.WorkspaceMembers.AnyAsync(m => m.User.UserId == actor && m.User.IsEnabled
                && m.Workspace.WorkspaceId == workspaceId && m.Workspace.IsEnabled
                && m.AccessLevel >= WorkspaceAccessPolicy.ReadOnly, ct);
        if (!allowed) return StatusCode(StatusCodes.Status403Forbidden);

        var listing = nodes?.List(workspaceId) ?? [];
        object visible = admin ? listing : listing.Select(n => new { n.NodeId, n.Name, n.State, n.Selectable });
        return Ok(new { enabled = nodes != null, local = "local", nodes = visible });
    }

    private async Task<bool> CanManageAsync(PlatformDbContext db, string workspaceId, CancellationToken ct) =>
        ActorId is { } actor && User.IsInRole("admin") &&
        await WorkspaceAccessQuery.FindUserTypeAsync(db, workspaceId, actor, WorkspaceAccessPolicy.ReadOnly, ct) == UserType.Admin;

    [Authorize(Roles = "admin")]
    [HttpGet("{nodeId:guid}")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Detail(string workspaceId, Guid nodeId,
        [FromServices] PlatformDbContext db, CancellationToken ct)
    {
        if (!await CanManageAsync(db, workspaceId, ct)) return StatusCode(StatusCodes.Status403Forbidden);
        return nodeId != Guid.Empty && nodes?.Detail(workspaceId, new(nodeId)) is { } detail
            ? Ok(detail) : NotFound();
    }

    [Authorize(Roles = "admin")]
    [HttpGet("{nodeId:guid}/telemetry")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Telemetry(string workspaceId, Guid nodeId,
        [FromServices] PlatformDbContext db, CancellationToken ct)
    {
        if (!await CanManageAsync(db, workspaceId, ct)) return StatusCode(StatusCodes.Status403Forbidden);
        if (nodeId == Guid.Empty || nodes?.Detail(workspaceId, new(nodeId)) is not { } row) return NotFound();
        return Ok(new { row.NodeId, row.Generation, row.LastHeartbeat, row.RttMs, row.Metrics, row.HeartbeatHistory });
    }

    [Authorize(Roles = "admin")]
    [HttpGet("{nodeId:guid}/operations")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Operations(string workspaceId, Guid nodeId,
        [FromServices] PlatformDbContext db, CancellationToken ct)
    {
        if (!await CanManageAsync(db, workspaceId, ct)) return StatusCode(StatusCodes.Status403Forbidden);
        return nodeId != Guid.Empty && nodes?.Operations(workspaceId, new(nodeId)) is { } page
            ? Ok(page) : NotFound();
    }

    [Authorize(Roles = "admin")]
    [HttpPost("{nodeId:guid}/operations/{opId}/cancel")]
    public async Task<IActionResult> CancelOp(string workspaceId, Guid nodeId, string opId,
        [FromServices] PlatformDbContext db, CancellationToken ct)
    {
        if (!await CanManageAsync(db, workspaceId, ct)) return StatusCode(StatusCodes.Status403Forbidden);
        if (nodeId == Guid.Empty || !OperationId.IsValid(opId)) return NotFound();
        try
        {
            _cancelTarget = nodes?.CancelOperation(workspaceId, new(nodeId), new(opId));
            return _cancelTarget == null ? NotFound() : Accepted();
        }
        catch (NodeUnavailableException ex) { return Conflict(new { message = ex.Message }); }
    }

    [Authorize(Roles = "admin")]
    [HttpGet("audit")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Audit(string workspaceId, [FromQuery] NodeAuditQuery query,
        [FromServices] PlatformDbContext db, CancellationToken ct)
    {
        if (!await CanManageAsync(db, workspaceId, ct)) return StatusCode(StatusCodes.Status403Forbidden);
        if (nodes == null) return NotFound();
        try { return Ok(nodes.Audit(workspaceId, query)); }
        catch (ArgumentException ex) { return BadRequest(new { message = ex.Message }); }
    }

    // The general workspace notification stream also has non-admin readers.
    [Authorize(Roles = "admin")]
    [HttpGet("events")]
    public async Task<IActionResult> Events(string workspaceId, [FromServices] PlatformDbContext db, CancellationToken ct)
    {
        if (!await CanManageAsync(db, workspaceId, ct)) return StatusCode(StatusCodes.Status403Forbidden);
        if (nodes == null) return NotFound();
        using var subscription = nodes.Subscribe(workspaceId);
        var reader = subscription.Reader;
        SseResponseWriter.Configure(Response);
        Response.Headers.CacheControl = "no-store, no-transform";
        var expires = long.TryParse(User.FindFirst("exp")?.Value, out var exp) ? exp : long.MaxValue;
        var nextCheck = DateTimeOffset.UtcNow.Add(SseResponseWriter.HeartbeatInterval);
        try
        {
            await SseResponseWriter.WriteHeartbeatAsync(Response, ct);
            Task<bool>? ready = null;
            while (!ct.IsCancellationRequested)
            {
                ready ??= reader.WaitToReadAsync(ct).AsTask();
                try { if (!await ready.WaitAsync(SseResponseWriter.HeartbeatInterval, ct)) break; }
                catch (TimeoutException) { } // Reuse the outstanding read after the keepalive.
                var now = DateTimeOffset.UtcNow;
                if (now.ToUnixTimeSeconds() >= expires) break;
                if (now >= nextCheck)
                {
                    if (!await CanManageAsync(db, workspaceId, ct)) break;
                    nextCheck = now.Add(SseResponseWriter.HeartbeatInterval);
                }
                if (!ready.IsCompleted)
                {
                    await SseResponseWriter.WriteHeartbeatAsync(Response, ct);
                    continue;
                }
                ready = null;
                if (reader.TryRead(out var message))
                    await SseResponseWriter.WriteFrameAndFlushAsync(Response,
                        ServerSentEventFrame.Json(message.Type, message), ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (IOException) { logger.LogDebug("Node event stream disconnected"); }
        return new EmptyResult();
    }

    [Authorize(Roles = "admin")]
    [HttpPost("{nodeId:guid}/ping")]
    public Task<IActionResult> Ping(string workspaceId, Guid nodeId, [FromServices] PlatformDbContext db,
        CancellationToken ct) => ProbeAsync(workspaceId, nodeId, db, ct, reprobe: false);

    [Authorize(Roles = "admin")]
    [HttpPost("{nodeId:guid}/reprobe")]
    public Task<IActionResult> Reprobe(string workspaceId, Guid nodeId, [FromServices] PlatformDbContext db,
        CancellationToken ct) => ProbeAsync(workspaceId, nodeId, db, ct, reprobe: true);

    private async Task<IActionResult> ProbeAsync(string workspaceId, Guid nodeId, PlatformDbContext db,
        CancellationToken ct, bool reprobe)
    {
        if (!await CanManageAsync(db, workspaceId, ct)) return StatusCode(StatusCodes.Status403Forbidden);
        if (nodes == null || nodeId == Guid.Empty || nodes.Detail(workspaceId, new(nodeId)) == null) return NotFound();
        try
        {
            if (reprobe)
                return Ok(new { nodeId, capabilities = await nodes.ReprobeAsync(workspaceId, new(nodeId), ct) });
            return Ok(new { nodeId, rttMs = await nodes.PingAsync(workspaceId, new(nodeId), ct) });
        }
        catch (ReprobeLimitedException ex)
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, new { message = ex.Message });
        }
        catch (NodeUnavailableException ex) { return Conflict(new { message = ex.Message }); }
        catch (TimeoutException)
        {
            return StatusCode(StatusCodes.Status504GatewayTimeout, new { message = "能力探测超时，请检查节点连接后重试。" });
        }
    }

    async Task IAsyncActionFilter.OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (HttpMethods.IsGet(Request.Method))
        {
            await next();
            return;
        }

        var actor = ActorId;
        var status = StatusCodes.Status500InternalServerError;
        try
        {
            if (actor == null)
            {
                status = StatusCodes.Status403Forbidden;
                context.Result = StatusCode(status);
                return;
            }
            var executed = await next();
            if (executed.Exception == null)
                status = (executed.Result as IStatusCodeActionResult)?.StatusCode ?? Response.StatusCode;
        }
        finally
        {
            var workspace = (string)RouteData.Values["workspaceId"]!;
            var agent = _cancelTarget?.AgentId ?? RouteData.Values["agentId"] as string;
            var task = _cancelTarget?.TaskId ?? RouteData.Values["taskId"] as string;
            context.ActionArguments.TryGetValue("request", out var request);
            var force = request is BindingRequest { Force: true };
            var action = force ? ForceUnbindResult.Action : ControllerContext.ActionDescriptor.ActionName.ToLowerInvariant();
            var node = request switch
            {
                BindingRequest { Force: true } => _forceUnbind?.NodeId,
                BindingRequest { NodeBinding: "local" } => "local",
                BindingRequest binding => AuditNode(binding.NodeBinding),
                OverrideRequest { NodeOverride: null } => "clear",
                OverrideRequest change => AuditNode(change.NodeOverride),
                _ => RouteData.Values["nodeId"] is string id ? AuditNode(id) : null
            };
            // Never serialize a request, response, exception or pairing command into the audit trail.
            logger.Log(force ? LogLevel.Warning : LogLevel.Information,
                "NodeManagement actor={ActorId} workspace={WorkspaceId} action={Action} node={NodeId} agent={AgentId} task={TaskId} status={Status} sourceState={SourceState}",
                actor, workspace, action, node, agent, task, status, _forceUnbind?.State);
            try
            {
                // A successful force_unbind was audited in the same transaction as the release.
                if (_forceUnbind is not { Released: true })
                    nodes?.AuditManagement(actor ?? "unknown", workspace, action, node, agent, task, status);
            }
            catch (Microsoft.Data.Sqlite.SqliteException ex)
            {
                // Preserve the original result: the operation may already have committed.
                logger.LogError("NodeManagement audit persistence failed, SQLite code {Code}", ex.SqliteErrorCode);
            }
        }
    }

    private static string AuditNode(string? value) => Guid.TryParse(value, out var id) && id != Guid.Empty
        ? id.ToString("D") : "invalid";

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
        [FromServices] PlatformDbContext db, CancellationToken ct)
    {
        if (request.Force && !await CanManageAsync(db, workspaceId, ct))
            return StatusCode(StatusCodes.Status403Forbidden);
        if (nodes == null || await agents.GetAgentAsync(workspaceId, agentId, ct) is not { IsFrozen: false })
            return NotFound();
        try
        {
            if (request.Force)
            {
                if (request.NodeBinding != "local")
                    return BadRequest(new { message = "强制解绑只能切换回本机。" });
                _forceUnbind = nodes.TryForceUnbind(workspaceId, agentId, ActorId!, ct);
                return _forceUnbind.Released ? NoContent() :
                    Conflict(new { message = "仅当原节点已离线、失联或被吊销时才能强制解绑。请刷新节点状态后重试。" });
            }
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
