using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Orchestration;
using PuddingCode.Platform;
using PuddingCode.Tools;
using PuddingPlatform.Data;
using PuddingPlatform.Services;

namespace PuddingPlatform.Controllers.Api;

/// <summary>Resolve resource-only endpoints against server-owned records. Missing or ambiguous ownership fails closed.</summary>
internal sealed class WorkspaceResourceOwner(PlatformDbContext db, IServiceProvider services, CancellationToken ct)
{
    // Only a first turn or a first goal command can establish a new conversation in a bound
    // workspace. A conflicting or ambiguous record never qualifies as a new conversation.
    private static string? NewConversationWorkspace(ActionExecutingContext context, string id)
    {
        if (PuddingChatScope.ScopedSessionKey.IsTaskSession(id) || id.StartsWith("pipe-", StringComparison.Ordinal))
            return null;
        var canCreate = context.Controller is GoalCommandsController ||
            (context.Controller is ConversationTurnsController &&
             context.ActionDescriptor.RouteValues["action"] == nameof(ConversationTurnsController.SubmitTurn));
        return canCreate && context.ActionArguments.TryGetValue("workspaceId", out var bound) ? bound as string : null;
    }

    internal bool HasResource(ActionExecutingContext context)
    {
        var route = context.RouteData.Values;
        return context.Controller switch
        {
            GoalQueriesController => route.ContainsKey("goalId"),
            SubAgentRunController => route.ContainsKey("runId"),
            EventDiagnosticsController => route.ContainsKey("eventId"),
            ToolApprovalAdminApiController => !context.HttpContext.User.IsInRole("admin") && route.ContainsKey("ruleId"),
            AgentOrchestrationApiController or AgentOrchestrationLayoutApiController =>
                route.ContainsKey("revisionId") || route.ContainsKey("graphId") || route.ContainsKey("runId"),
            _ => false
        };
    }

    internal async Task<string?> ResolveAsync(ActionExecutingContext context, string? session, string? task, string? agent)
    {
        var owners = new HashSet<string?>(StringComparer.Ordinal);
        if (session != null) owners.Add(context.Controller is IWorkspaceSessionResource resource
            ? resource.WorkspaceForSession(session) : await SessionAsync(context, session));
        if (task != null)
            owners.Add(await UniqueAsync(db.WorkspaceTasks.Where(t => t.TaskId == task).Select(t => t.WorkspaceId)));
        if (agent != null)
        {
            var files = services.GetService<WorkspaceAgentFileService>();
            var manifestOwner = files == null ? null : await files.WorkspaceForAgentAsync(agent, ct);
            if (manifestOwner != null) owners.Add(manifestOwner);
            var matches = db.WorkspaceAgents.Where(a => a.AgentId == agent).Select(a => a.Workspace.WorkspaceId)
                .Union(db.ConversationCatalogs.Where(c => c.AgentId == agent).Select(c => c.WorkspaceId))
                .Union(db.EventQueue.Where(e => e.AgentId == agent && e.WorkspaceId != null).Select(e => e.WorkspaceId!));
            var recorded = await matches.Distinct().Take(2).ToListAsync(ct);
            if (recorded.Count == 0 && manifestOwner == null) return null;
            owners.UnionWith(recorded);
        }

        var route = context.RouteData.Values;
        switch (context.Controller)
        {
            case GoalQueriesController when route["goalId"] is string goal:
                owners.Add(await db.GoalRuns.Where(g => g.GoalRunId == goal).Select(g => g.WorkspaceId).SingleOrDefaultAsync(ct));
                break;
            case SubAgentRunController when route["runId"] is string run:
                owners.Add(await db.SubAgentRuns.Where(r => r.RunId == run).Select(r => r.WorkspaceId).SingleOrDefaultAsync(ct));
                break;
            case EventDiagnosticsController when route["eventId"] is string evt:
                owners.Add(await db.EventQueue.Where(e => e.EventId == evt).Select(e => e.WorkspaceId).SingleOrDefaultAsync(ct));
                break;
            case ToolApprovalAdminApiController when route["ruleId"] is string rule:
                owners.Add((await services.GetRequiredService<IToolApprovalAllowlistStore>().GetAsync(rule, ct))?.WorkspaceId);
                break;
            case AgentOrchestrationApiController or AgentOrchestrationLayoutApiController:
                var store = services.GetRequiredService<IAgentOrchestrationQueryStore>();
                if (route["graphId"] is string graph) owners.Add((await store.GetLatestRevisionAsync(graph, ct))?.WorkspaceId);
                if (route["revisionId"] is string revision) owners.Add((await store.GetRevisionAsync(revision, ct))?.WorkspaceId);
                if (route["runId"] is string execution) owners.Add((await store.GetRunAsync(execution, ct))?.WorkspaceId);
                break;
        }
        return owners.Count == 1 ? owners.Single() : null;
    }

    internal async Task<string?> SessionAsync(ActionExecutingContext? context, string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        var sessions = services.GetService<ISessionRepository>();
        var live = sessions == null ? null : await sessions.GetAsync(id, ct);
        var catalog = await db.ConversationCatalogs.Where(c => c.ConversationId == id)
            .Select(c => c.WorkspaceId).SingleOrDefaultAsync(ct);
        if (live != null && catalog != null && live.WorkspaceId != catalog) return null;
        if (live != null || catalog != null) return live?.WorkspaceId ?? catalog;

        // Workflow sessions and imported transcripts may have no hot session record.
        var recorded = await db.ChatExecutionCommands.Where(c => c.SessionId == id).Select(c => c.WorkspaceId)
            .Union(db.AcceptanceBatches.Where(b => b.ConversationId == id).Select(b => b.WorkspaceId))
            .Union(db.ConversationTurns.Where(t => t.ConversationId == id).Select(t => t.WorkspaceId))
            .Union(db.ConversationEvents.Where(e => e.ConversationId == id).Select(e => e.WorkspaceId))
            .Union(db.ChatMessages.Where(m => m.SessionId == id).Select(m => m.WorkspaceId))
            .Union(db.GoalRuns.Where(g => g.CurrentConversationId == id).Select(g => g.WorkspaceId))
            .Distinct().Take(2).ToListAsync(ct);
        return recorded.Count switch
        {
            0 => context == null ? null : NewConversationWorkspace(context, id),
            1 => recorded[0],
            _ => null
        };
    }

    private async Task<string?> UniqueAsync(IQueryable<string> query)
    {
        var values = await query.Distinct().Take(2).ToListAsync(ct);
        return values.Count == 1 ? values[0] : null;
    }
}
