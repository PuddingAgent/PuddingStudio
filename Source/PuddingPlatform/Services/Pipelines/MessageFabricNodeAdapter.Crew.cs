using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Pipelines;
using PuddingCode.Runtime;
using PuddingCode.Tasks;
using PuddingPipelineDsl;
using PuddingPipelineRouting;
using PuddingPlatform.Data;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatform.Services.Pipelines;

public sealed partial class MessageFabricNodeAdapter
{
    private sealed record CardScope(string TaskId, string? ParentId, string[] Paths);

    // Same boundary as AG-3 assignment: the task or its direct, live parent in this workspace.
    // Read the relation from the task store again at admission, execution and verification.
    private static async Task<CardScope> ReadScopeAsync(PlatformDbContext db, string ws, string task, CancellationToken ct)
    {
        var card = await db.WorkspaceTasks.AsNoTracking().Where(t => t.WorkspaceId == ws && t.TaskId == task)
            .Select(t => new { t.ParentTaskId, t.WritePlanJson, t.Status }).SingleOrDefaultAsync(ct);
        if (card == null || TaskStateMachine.IsTerminal(card.Status)) throw new GateIssue("workflow_task_closed");
        var parent = card.ParentTaskId;
        if (parent != null)
        {
            var state = await db.WorkspaceTasks.AsNoTracking().Where(t => t.WorkspaceId == ws && t.TaskId == parent)
                .Select(t => (WorkspaceTaskStatus?)t.Status).SingleOrDefaultAsync(ct);
            if (state == null || TaskStateMachine.IsTerminal(state.Value)) parent = null;
        }
        return new(task, parent, TaskWritePlans.Read(card.WritePlanJson)?.WriteScopes ?? []);
    }

    // Called inside the same SQLite writer transaction that publishes the reservation.
    internal async Task<string> SelectAsync(PlatformDbContext db, TaskGatePolicy policy,
        PipelineExecutorPool pool, string actor, string? original, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var crew = scope.ServiceProvider.GetRequiredService<ITaskCrewAgentService>();
        var ws = policy.WorkspaceId;
        var task = policy.TaskId;
        var now = DateTimeOffset.UtcNow;
        var milliseconds = now.ToUnixTimeMilliseconds();
        var busy = await db.ChatExecutionCommands.Where(c => c.WorkspaceId == ws &&
            (c.Status == "pending" || c.Status == "running" || c.Status == "leased" || c.Status == "cancel_requested" ||
            db.ExecutionRuns.Any(r => r.CommandId == c.CommandId && r.CompletedAt == null && r.LeaseUntil > milliseconds))).Select(c => c.AgentInstanceId).ToListAsync(ct);
        var reservations = await db.AgentExecutionReservations.Where(r => r.WorkspaceId == ws && r.Status == "active")
            .Select(r => new { r.AgentId, r.LeaseUntilUtc }).ToListAsync(ct);
        busy.AddRange(reservations.Where(r => r.LeaseUntilUtc > now).Select(r => r.AgentId));
        busy.AddRange(await db.Database.SqlQuery<string>($"""
            SELECT d.receiver Value FROM workflow_dispatches d JOIN pipeline_runs r ON r.run_id=d.run
            WHERE d.workspace={ws} AND d.state IN ('queued','sent','accepted','closing','signing')
              AND d.due>{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}
            """).ToListAsync(ct));

        var roster = new List<CrewCandidate>();
        var card = await ReadScopeAsync(db, ws, task, ct);
        string[] sources = card.ParentId == null ? [task] : [task, card.ParentId];
        foreach (var source in sources)
        foreach (var member in await crew.ListAsync(ws, source, false, ct))
        {
            if (member.RoleTag != pool.RoleTag || original != null && original != member.AgentId) continue;
            var manifest = await crew.ReadCallerAsync(ws, member.AgentId, ct);
            if (!Matches(manifest, ws, card, member.AgentId, actor, pool) || manifest!.BoundTaskId != source ||
                manifest.Crew!.Driver != member.Driver) continue;
            roster.Add(new(member.AgentId, member.RoleTag, member.Driver,
                member.IsEnabled && member.ReclaimedAtUtc == null, source != task));
        }
        List<string> forbidden = [policy.Workflow!.Relay!.PlannerId, policy.ReviewerAgentId, policy.ReviewActorId];
        if (policy.ApproverId != null) forbidden.Add(policy.ApproverId);
        if (CrewRouting.Select(pool, roster, forbidden) == null) throw new GateIssue("workflow_crew_missing");
        return CrewRouting.Select(pool, roster, [.. forbidden, .. busy])?.Id ?? throw new GateIssue("workflow_crew_busy");
    }

    internal async Task CheckWriteScopesAsync(PlatformDbContext db, string workspace, string task, string agent, string actor,
        PipelineExecutorPool pool, string[] files, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var crew = scope.ServiceProvider.GetRequiredService<ITaskCrewAgentService>();
        var member = await crew.ReadCallerAsync(workspace, agent, ct);
        var card = await ReadScopeAsync(db, workspace, task, ct);
        if (!Matches(member, workspace, card, agent, actor, pool)) throw new GateIssue("workflow_member_changed");
        var scopesAllowed = member!.Crew!.WriteScopes;
        var outside = files.Where(f => !Allows(scopesAllowed, f) || !Allows(card.Paths, f)).ToArray();
        if (outside.Length > 0) throw new GateIssue("crew_write_scope", true, GateJson.Serialize(outside));
    }

    private static bool Allows(string[] paths, string file) =>
        paths.Length == 0 || paths.Any(p => TaskWritePlans.Contains(p, file));

    private static bool Matches(AgentInstanceManifest? m, string ws, CardScope card, string id, string actor,
        PipelineExecutorPool pool) => pool.IsValid && m is { Lifecycle: "TaskBound", ReclaimedAtUtc: null,
        IsFrozen: false, IsEnabled: true, Crew: not null } && m.WorkspaceId == ws && m.AgentInstanceId == id &&
        CrewRouting.InScope(card.TaskId, card.ParentId, m.BoundTaskId) && m.Crew.RoleTag == pool.RoleTag &&
        m.Crew.OwnerId == actor && (pool.RoleTag != "coder" || card.Paths.All(p => Allows(m.Crew.WriteScopes, p))) &&
        (m.CliBinding == null ? m.Crew.Driver == "builtin" : m.CliBinding.ActorId == actor);

    private static WorkflowNodeInvocation CliInvocation(IServiceProvider services, PipelineNodeAgentTurnRequest request,
        string? driver)
    {
        var binding = services.GetRequiredService<IRuntimeBridgeBindingResolver>()
            .Resolve(request.WorkspaceId, request.Node.TargetAgentId!, request.ActorId);
        if (binding.ProviderId is not ("cli:codex" or "cli:antigravity" or "cli:dsh") ||
            driver != null && binding.ProviderId != "cli:" + driver)
            throw new GateIssue("workflow_cli_unavailable");
        return new(request, binding.ProviderId, binding.Revision, "workflow.cli");
    }

    internal static async Task<WorkflowNodeInvocation> BindCrewAsync(IServiceScopeFactory scopes, PlatformDbContext db,
        PipelineNodeAgentTurnRequest request, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var services = scope.ServiceProvider;
        var id = request.Node.TargetAgentId!;
        var member = await services.GetRequiredService<ITaskCrewAgentService>().ReadCallerAsync(request.WorkspaceId, id, ct);
        if (request.TaskId == null || request.Node.ExecutorPool is not { } pool ||
            !Matches(member, request.WorkspaceId, await ReadScopeAsync(db, request.WorkspaceId, request.TaskId, ct),
                id, request.ActorId, pool))
            throw new GateIssue("workflow_member_changed");
        if (member!.CliBinding != null) return CliInvocation(services, request, member.Crew!.Driver);
        var route = AgentRuntimeProfileResolver.ResolveConsciousLlm(member, id, "taskCrew",
            services.GetRequiredService<ILlmConfigService>());
        return new(request, route.ProviderId, route.ModelId, "workflow.crew");
    }

    internal static async Task<bool> RevalidateAsync(IServiceScopeFactory scopes, PlatformDbContext db,
        string command, CancellationToken ct)
    {
        var json = await db.ChatExecutionCommands.Where(c => c.CommandId == command)
            .Select(c => c.WorkflowNodeJson).SingleAsync(ct);
        var invocation = JsonSerializer.Deserialize<WorkflowNodeInvocation>(json!)!;
        return invocation == await BindCrewAsync(scopes, db, invocation.Request, ct);
    }
}
