using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;

namespace PuddingPlatform.Controllers.Api;

/// <summary>Apply the same workspace grant to search results, task evidence and canonical Workflow session replay.</summary>
internal sealed class WorkspaceEvidenceAccessAttribute(bool readOnly = false, bool workflowSessionsOnly = false) : ActionFilterAttribute
{
    public override async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var route = context.RouteData.Values;
        var session = (route["conversationId"] ?? route["sessionId"]) as string;
        if (workflowSessionsOnly && session?.StartsWith("pipe-", StringComparison.Ordinal) != true)
        {
            await next();
            return;
        }
        var http = context.HttpContext;
        var ct = http.RequestAborted;
        var db = http.RequestServices.GetRequiredService<PlatformDbContext>();
        context.ActionArguments.TryGetValue("workspaceId", out var workspaceArg);
        var workspace = workspaceArg as string ?? route["workspaceId"] as string;
        if (context.ActionArguments.TryGetValue("request", out var request) && request is MessageSearchRequest search)
            workspace = search.WorkspaceId;
        if (workflowSessionsOnly)
        {
            var owner = await db.ChatExecutionCommands.AsNoTracking().Where(c => c.SessionId == session && c.WorkflowNodeJson != null)
                .Select(c => c.WorkspaceId).FirstOrDefaultAsync(ct);
            if (owner == null || (workspace != null && workspace != owner))
            {
                context.Result = new NotFoundResult();
                return;
            }
            workspace = owner;
        }

        var user = http.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? http.User.FindFirstValue("sub");
        var method = http.Request.Method;
        var capability = context.ActionDescriptor.EndpointMetadata.OfType<RequireWorkspaceCapabilityAttribute>().LastOrDefault();
        var scoped = capability != null && http.Features.Get<AuthorizedWorkspace>() is { } grant &&
            grant.WorkspaceId == workspace && grant.Actor == user && grant.Allows(capability.Capability);
        var minimum = scoped || readOnly || HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method)
            ? WorkspaceAccessPolicy.ReadOnly : WorkspaceAccessPolicy.Write;
        // This narrower evidence policy also rejects disabled workspaces, including for global admins.
        if (workspace == null || user == null || await WorkspaceAccessQuery.FindUserTypeAsync(db, workspace, user, minimum, ct) == null)
        {
            context.Result = new NotFoundResult();
            return;
        }
        if (route["runId"] is string runId && !await db.Database.SqlQuery<int>(
            $"SELECT 1 AS Value FROM pipeline_runs WHERE workspace_id={workspace} AND run_id={runId}").AnyAsync(ct))
        {
            context.Result = new NotFoundResult();
            return;
        }
        await next();
    }
}
