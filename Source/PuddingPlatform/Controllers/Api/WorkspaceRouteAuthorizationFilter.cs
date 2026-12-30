using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.EntityFrameworkCore;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Dtos;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Security;

namespace PuddingPlatform.Controllers.Api;

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public class RequireWorkspaceAccessAttribute(WorkspaceAccessPolicy level, string parameter = "workspaceId")
    : Attribute
{
    public WorkspaceAccessPolicy Level { get; } = level;
    public string Parameter { get; } = parameter;
}

public sealed class RequireWorkspaceCapabilityAttribute(WorkspaceCapability capability, string parameter = "workspaceId")
    : RequireWorkspaceAccessAttribute(WorkspaceAccessPolicy.ReadOnly, parameter)
{
    public WorkspaceCapability Capability { get; } = capability;
}

internal sealed record AuthorizedWorkspace(string WorkspaceId, string Actor, WorkspaceAccessPolicy Level, string Role)
{
    public bool Allows(WorkspaceCapability capability) => WorkspaceRoles.Allows(Role, capability);
}

/// <summary>For controllers whose session keys refer to a different server-owned store.</summary>
public interface IWorkspaceSessionResource
{
    string? WorkspaceForSession(string sessionId);
}

/// <summary>
/// Check workspace routes before controller activation or file upload. Then check bound payloads
/// and resource owners before MVC validation and the narrower evidence/task chat filters.
/// Route, header, query, bound payload and persisted resource must agree. A hint never proves ownership.
/// </summary>
public sealed class WorkspaceRouteAuthorizationFilter(PlatformDbContext db) : IAsyncActionFilter, IAsyncResourceFilter
{
    private static bool Exempt(FilterContext context) =>
        context.ActionDescriptor.EndpointMetadata.OfType<IAllowAnonymous>().Any() ||
        context.HttpContext.User.Identity is { IsAuthenticated: true, AuthenticationType: ExternalAccessTokenAuthentication.Scheme };

    internal static bool ReadMethod(string method) =>
        HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method);

    private static WorkspaceAccessPolicy Minimum(FilterContext context) =>
        context.ActionDescriptor.EndpointMetadata.OfType<RequireWorkspaceAccessAttribute>().LastOrDefault()?.Level ??
        (ReadMethod(context.HttpContext.Request.Method) ? WorkspaceAccessPolicy.ReadOnly : WorkspaceAccessPolicy.Write);

    // MVC creates a filter per request. Do not cache permissions across requests.
    private AuthorizedWorkspace? _grant;

    private async Task<IActionResult?> CheckAsync(FilterContext context, string id, string actor)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Trim() != id) return Denied(id);
        if (_grant is not { } grant || grant.WorkspaceId != id || grant.Actor != actor)
        {
            var role = await WorkspaceAccessQuery.GetRoleAsync(db, id, actor, context.HttpContext.RequestAborted);
            grant = new(id, actor, WorkspaceRoles.Level(role), role);
            _grant = grant;
        }
        var capability = context.ActionDescriptor.EndpointMetadata.OfType<RequireWorkspaceCapabilityAttribute>().LastOrDefault();
        // Feedback identities may open the board and their attachments, never development sessions or source files.
        if (grant.Role is "reporter" or "qa" && context.ActionDescriptor is
            Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor action &&
            action.ControllerTypeInfo.AsType() is var controller &&
            (controller == typeof(SessionApiController) || controller == typeof(SessionEventsController) ||
             controller == typeof(ConversationOpenApiController) || controller == typeof(ConversationTurnsController) ||
             controller == typeof(ScopedChatController) || controller == typeof(MessageSearchController) ||
             controller == typeof(WorkspaceFileApiController) || controller == typeof(WorkspaceFileSearchController) ||
             controller == typeof(WorkspaceGitApiController) || controller == typeof(WorkspaceGitHubApiController) ||
             controller == typeof(WorkspaceGitWorktreesApiController) || controller == typeof(TaskDeliverablesController)))
            return Denied(id);
        return grant.Level < Minimum(context) || grant.Level == WorkspaceAccessPolicy.None ||
            capability != null && !grant.Allows(capability.Capability)
            ? Denied(id, grant.Level == WorkspaceAccessPolicy.ReadOnly && !ReadMethod(context.HttpContext.Request.Method))
            : null;
    }

    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        var key = context.ActionDescriptor.EndpointMetadata.OfType<RequireWorkspaceAccessAttribute>()
            .LastOrDefault()?.Parameter ?? "workspaceId";
        if (!Exempt(context) && context.RouteData.Values[key] is string workspace)
        {
            context.Result = ChatOwner.Authenticated(context.HttpContext.User) is { } actor
                ? await CheckAsync(context, workspace, actor) : new UnauthorizedResult();
            if (context.Result != null) return;
        }
        await next();
    }

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var http = context.HttpContext;
        var metadata = context.ActionDescriptor.EndpointMetadata;
        if (Exempt(context))
        {
            await next();
            return;
        }

        var request = http.Request;
        var ct = http.RequestAborted;
        var requirement = metadata.OfType<RequireWorkspaceAccessAttribute>().LastOrDefault();

        var route = context.RouteData.Values;
        var workspaces = new HashSet<string>(StringComparer.Ordinal);
        var sessions = new HashSet<string>(StringComparer.Ordinal);
        var tasks = new HashSet<string>(StringComparer.Ordinal);
        var agents = new HashSet<string>(StringComparer.Ordinal);
        void Collect(string key, HashSet<string> values)
        {
            if (route[key] is string id) values.Add(id);
            foreach (var value in request.Query[key]) values.Add(value ?? "");
            if (context.ActionArguments.TryGetValue(key, out var arg) && arg is string bound) values.Add(bound);
        }

        Collect("workspaceId", workspaces);
        if (requirement is { Parameter: not "workspaceId" }) Collect(requirement.Parameter, workspaces);
        foreach (var value in request.Headers["X-Workspace-Id"]) workspaces.Add(value ?? "");
        Collect("sessionId", sessions);
        Collect("conversationId", sessions);
        Collect("parentSessionId", sessions);
        Collect("taskId", tasks);
        Collect("agentId", agents);

        foreach (var parameter in context.ActionDescriptor.Parameters)
        {
            var source = parameter.BindingInfo?.BindingSource;
            if ((source != BindingSource.Body && source != BindingSource.Query) ||
                !context.ActionArguments.TryGetValue(parameter.Name, out var model) || model is null or string ||
                model is CreateWorkspaceRequest) continue;
            // Inspect only model-bound input, never services or arbitrary nested client metadata.
            var modelWorkspace = model.GetType().GetProperty("WorkspaceId")?.GetValue(model) as string;
            if (modelWorkspace != null) workspaces.Add(modelWorkspace);
            if (model.GetType().GetProperty("SessionId")?.GetValue(model) is string { Length: > 0 } session)
                sessions.Add(session);
            if (model.GetType().GetProperty("TaskId")?.GetValue(model) is string { Length: > 0 } task)
                tasks.Add(task);
            // An unused query/header hint must not turn an agent-only operation into a scoped one.
            if (modelWorkspace == null && !context.ActionArguments.ContainsKey("workspaceId") &&
                model.GetType().GetProperty("AgentId")?.GetValue(model) is string { Length: > 0 } agent)
                agents.Add(agent);
            if (model.GetType().GetProperty("ConversationSessionId")?.GetValue(model) is string { Length: > 0 } conversation)
                sessions.Add(conversation);
        }

        var workspaceId = workspaces.FirstOrDefault();
        var owner = new WorkspaceResourceOwner(db, http.RequestServices, ct);
        var scopedRoute = route.ContainsKey("workspaceId") || (requirement != null && route.ContainsKey(requirement.Parameter));
        var needsOwner = sessions.Count > 0 || (!scopedRoute && (tasks.Count > 0 || agents.Count > 0)) ||
            owner.HasResource(context);
        if (requirement == null && !needsOwner && workspaces.Count == 0 && !scopedRoute)
        {
            await next();
            return;
        }

        if (ChatOwner.Authenticated(http.User) is not { } userId)
        {
            context.Result = new UnauthorizedResult();
            return;
        }

        if (workspaces.Count > 1 || (workspaceId != null && string.IsNullOrWhiteSpace(workspaceId)) ||
            sessions.Count > 1 || tasks.Count > 1 || agents.Count > 1)
        {
            context.Result = Denied(workspaceId ?? "");
            return;
        }

        if (context.Controller is GoalQueriesController && route.ContainsKey("conversationId") &&
            !request.Headers.ContainsKey("X-Workspace-Id"))
        {
            context.Result = new BadRequestResult();
            return;
        }
        if (needsOwner)
        {
            var resolved = await owner.ResolveAsync(context, sessions.SingleOrDefault(),
                scopedRoute ? null : tasks.SingleOrDefault(), scopedRoute ? null : agents.SingleOrDefault());
            if (resolved == null && context.Controller is GoalQueriesController && route.ContainsKey("goalId"))
            {
                context.Result = ((GoalQueriesController)context.Controller).Problem(
                    statusCode: StatusCodes.Status404NotFound, title: "goal_not_found");
                return;
            }
            // A verified global admin can distinguish a missing session. Return the empty result
            // here, never dispatch an unowned request (including an idempotent repeat DELETE).
            if (resolved == null && workspaceId == null && sessions.Count == 1 && tasks.Count == 0 && agents.Count == 0 &&
                context.Controller is SessionApiController or SessionEventsController &&
                http.User.IsInRole("admin") && await db.AppUsers.AnyAsync(u =>
                    u.UserId == userId && u.IsEnabled && u.UserType == UserType.Admin, ct))
            {
                context.Result = context.Controller is SessionApiController && HttpMethods.IsDelete(request.Method)
                    ? new NoContentResult() : new NotFoundResult();
                return;
            }
            if (string.IsNullOrWhiteSpace(resolved) || (workspaceId != null && workspaceId != resolved))
            {
                context.Result = Denied(workspaceId ?? "");
                return;
            }
            workspaceId = resolved;
        }

        if (string.IsNullOrWhiteSpace(workspaceId))
        {
            context.Result = Denied("");
            return;
        }
        context.Result = await CheckAsync(context, workspaceId, userId);
        if (context.Result != null) return;
        http.Features.Set(_grant);
        await next();
    }

    internal static ObjectResult Denied(string workspaceId, bool readOnly = false) =>
        new ObjectResult(readOnly
            ? (object)new { code = "workspace_write_denied", workspaceId, requiredLevel = "Write", message = "您在当前工作空间仅拥有只读权限" }
            : new { code = "workspace_access_denied", workspaceId, message = "您没有该工作空间的访问权限" })
        { StatusCode = StatusCodes.Status403Forbidden };
}

/// <summary>
/// Role checks can fail before MVC runs. Preserve the workspace error contract in that case
/// without changing the policy decision or handling challenges and external authentication.
/// </summary>
public sealed class WorkspaceAuthorizationResultHandler : IAuthorizationMiddlewareResultHandler
{
    private readonly AuthorizationMiddlewareResultHandler _fallback = new();

    public async Task HandleAsync(RequestDelegate next, HttpContext context, AuthorizationPolicy policy,
        PolicyAuthorizationResult result)
    {
        if (result.Forbidden && context.User.Identity?.AuthenticationType != ExternalAccessTokenAuthentication.Scheme &&
            ChatOwner.Authenticated(context.User) is { } actor)
        {
            var key = context.GetEndpoint()?.Metadata.GetMetadata<RequireWorkspaceAccessAttribute>()?.Parameter ?? "workspaceId";
            var id = context.Request.RouteValues[key] as string ?? context.Request.Query[key].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(id))
            {
                var db = context.RequestServices.GetRequiredService<PlatformDbContext>();
                var level = await WorkspaceAccessQuery.GetEffectiveAccessAsync(db, id, actor, context.RequestAborted);
                var writeDenied = level == WorkspaceAccessPolicy.ReadOnly &&
                    !WorkspaceRouteAuthorizationFilter.ReadMethod(context.Request.Method);
                if (level == WorkspaceAccessPolicy.None || writeDenied)
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    await context.Response.WriteAsJsonAsync(WorkspaceRouteAuthorizationFilter.Denied(id, writeDenied).Value,
                        context.RequestAborted);
                    return;
                }
            }
        }
        await _fallback.HandleAsync(next, context, policy, result);
    }
}
