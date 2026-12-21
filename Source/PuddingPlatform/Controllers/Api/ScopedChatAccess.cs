using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using PuddingChatScope;
using PuddingCode.Platform;
using PuddingPlatform.Services;

namespace PuddingPlatform.Controllers.Api;

/// <summary>Never trust client-supplied ownership, scope or readOnly. A task hint can only narrow access.</summary>
public sealed class ScopedChatAccess(ISessionRepository sessions, IScopedChatSessionService scoped,
    IWorkspaceAgentCatalog catalog)
{
    public async Task<bool> AllowsSubmitAsync(HttpContext http, string id, string workspace,
        IReadOnlyList<string> agents, CancellationToken ct)
    {
        if (ScopedSessionKey.IsTaskSession(id))
            return agents is [var agent] && await AllowsAsync(http, id, ChatOperation.Submit, ct, workspace, agent);

        if (!await AllowsAsync(http, id, ChatOperation.Submit, ct)) return false;
        // Legacy rooms can have multiple recipients, but may never address a task-only instance.
        foreach (var recipient in agents.Distinct(StringComparer.Ordinal))
            if (await catalog.FindChatAgentAsync(workspace, recipient, ct) is { IsResident: false }) return false;
        return true;
    }

    public async Task<bool> AllowsAsync(HttpContext http, string sessionId, ChatOperation operation,
        CancellationToken ct, string? workspace = null, string? agentId = null)
    {
        var request = http.Request;
        var taskId = request.Query["taskId"].ToString();
        var taskHeader = request.Headers["X-Task-Id"].ToString();
        if (!ScopedSessionKey.IsTaskSession(sessionId))
            return taskId.Length == 0 && taskHeader.Length == 0;
        if (ChatOwner.Authenticated(http.User) is not { } owner) return false;
        var record = await sessions.GetAsync(sessionId, ct);
        if (record is not { PrincipalKind: "task-chat", AgentInstanceId: { } agent, PrincipalId: { } task }) return false;
        if ((workspace != null && workspace != record.WorkspaceId) || (agentId != null && agentId != agent)
            || (taskId.Length != 0 && taskId != task) || (taskHeader.Length != 0 && taskHeader != task)
            || (request.Headers.TryGetValue("X-Workspace-Id", out var ws) && ws.ToString() != record.WorkspaceId)
            || (request.Query.TryGetValue("workspaceId", out var queryWs) && queryWs.ToString() != record.WorkspaceId)
            || (request.Query.TryGetValue("agentId", out var queryAgent) && queryAgent.ToString() != agent))
            return false;
        var allowed = await scoped.CanAccessAsync(new(record.WorkspaceId, owner, SessionScope.TaskBound, agent, task),
            sessionId, operation, ct);
        if (allowed) http.Features.Set(new AuthorizedTaskChat(record, this));
        return allowed;
    }
}

internal sealed record AuthorizedTaskChat(SessionRecord Session, ScopedChatAccess Access);

/// <summary>Read and approval endpoints share a guard. Other mutations (including main-switch
/// compaction and delete) are deliberately unavailable for task chat.</summary>
public sealed class ScopedChatAccessFilter(ScopedChatAccess access) : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var route = context.RouteData.Values;
        if ((route["conversationId"] ?? route["sessionId"]) is not string id)
        {
            await next();
            return;
        }
        var http = context.HttpContext;
        var operation = context.Controller switch
        {
            ApprovalController or PlanController => ChatOperation.Approve,
            SessionEventsController when context.ActionDescriptor.RouteValues["action"] == nameof(SessionEventsController.EventsStream)
                => ChatOperation.Subscribe,
            _ => ChatOperation.History,
        };
        if ((ScopedSessionKey.IsTaskSession(id) && operation == ChatOperation.History && !HttpMethods.IsGet(http.Request.Method))
            || !await access.AllowsAsync(http, id, operation, http.RequestAborted))
        {
            context.Result = new NotFoundResult();
            return;
        }
        await next();
    }
}
