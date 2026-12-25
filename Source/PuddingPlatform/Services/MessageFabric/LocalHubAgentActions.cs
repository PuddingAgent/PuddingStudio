using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PuddingAgentHub.Contracts;
using PuddingCode.Configuration;
using PuddingCode.Runtime;
using PuddingCode.Tasks;
using PuddingMcpHub;
using PuddingMcpServer.Contracts;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Agents;
using PuddingPlatform.Services.ExternalApi;

namespace PuddingPlatform.Services.MessageFabric;

public sealed class LocalHubAgentActions(PlatformDbContext db, WorkspaceAgentFileService files,
    TaskCrewAgentService crew, IWorkspaceCliInstallations cli, ExternalApiIdempotencyStore operations,
    IOptions<WorkspaceTaskFeatureOptions> features, ExternalAgentBindingStore bindings)
{
    public async Task<object> ExecuteAsync(ExternalAgentBinding binding, AgentAction action, CancellationToken ct)
    {
        var who = new CrewPrincipal(binding.WorkspaceId, binding.AgentId, binding.ActorId);
        var user = await WorkspaceAccessQuery.FindUserTypeAsync(db, who.WorkspaceId, binding.ActorId,
            WorkspaceAccessPolicy.Manage, ct);
        if (user == null || !await db.Workspaces.AnyAsync(w => w.WorkspaceId == who.WorkspaceId && !w.IsFrozen, ct) ||
            bindings.Find(who.WorkspaceId, who.AgentId) is not { Enabled: true, TokenActive: true } current ||
            current.ActorId != who.ActorId || !current.AllowedHubPermissions.Contains(McpPermissionGroups.AgentManage))
            throw new HubException(HubError.Forbidden);
        if (user != UserType.Admin && action is (CreateAgent { AllowManage: true } or UpdateAgent { AllowManage: not null }))
            throw new HubException(HubError.Forbidden);

        var sources = cli.List(who.WorkspaceId, binding.ActorId);
        try
        {
            if (action is ListAgents list)
            {
                string? owner = null;
                if (list.TaskId is { } task)
                {
                    if (!features.Value.Enabled) throw new HubException(HubError.Forbidden);
                    var card = await db.WorkspaceTasks.AsNoTracking()
                        .Where(t => t.WorkspaceId == who.WorkspaceId && t.TaskId == task)
                        .Select(t => new { Owner = db.TaskAssignmentAttempts.Where(a => a.WorkspaceId == t.WorkspaceId &&
                            a.TaskId == t.TaskId && a.AttemptId == t.ActiveAssignmentId && a.ReleasedAtUtc == null)
                            .Select(a => a.AgentId).FirstOrDefault() ?? t.PreferredAgentId }).SingleOrDefaultAsync(ct)
                        ?? throw new HubException(HubError.TaskNotFound);
                    owner = card.Owner;
                }
                return (await files.CrewDirectoryAsync(who.WorkspaceId, ct))
                    .Where(a => a.Lifecycle is null or "Resident" or "TaskBound")
                    .Where(a => list.TaskId == null || a.BoundTaskId == list.TaskId || a.AgentInstanceId == owner)
                    .Where(a => !AgentAction.IsSensitive(a.AgentInstanceId))
                    .Select(View).OrderBy(a => a.AgentId, StringComparer.Ordinal).ToArray();
            }
            var write = (AgentWrite)action;
            var id = await WriteOnceAsync(who, write, sources, ct);
            return View(await files.CrewManifestAsync(who.WorkspaceId, id, ct) ?? throw new HubException(HubError.Forbidden));
        }
        catch (CrewException ex)
        {
            throw new HubException(ex.Code switch
            {
                CrewError.TaskNotFound => HubError.TaskNotFound,
                CrewError.TaskEnded => HubError.TaskEnded,
                CrewError.OperationConflict => HubError.OperationConflict,
                CrewError.Forbidden => HubError.Forbidden,
                _ => HubError.InvalidRequest
            });
        }
        catch (WorkspaceAuditAgentConflictException) { throw new HubException(HubError.OperationConflict); }
        catch (ArgumentException) { throw new HubException(HubError.InvalidRequest); }
        catch (KeyNotFoundException) { throw new HubException(HubError.Forbidden); }

        HubAgentView View(AgentInstanceManifest a)
        {
            static string? Public(string? value) => AgentAction.IsSensitive(value) ? null : value;
            var driver = a.CliBinding is { } b
                ? sources.FirstOrDefault(i => b.ActorId == binding.ActorId && i.InstallationId == b.InstallationId)?.Driver
                : sources.FirstOrDefault(i => i.AgentId == a.AgentInstanceId)?.Driver;
            var isCli = a.CliBinding != null || driver != null;
            var grant = a is { Lifecycle: null or "Resident", BoundTaskId: null, ReclaimedAtUtc: null, Capabilities.AllowTools: true } &&
                a.Capabilities.AllowedToolIds.Contains(IAgentManagementGrantChecker.Agents, StringComparer.OrdinalIgnoreCase);
            return new(a.AgentInstanceId, Public(a.DisplayName) ?? a.AgentInstanceId, a.Lifecycle ?? "Resident",
                Public(a.BoundTaskId), isCli ? "cli" : "api", Public(a.TemplateId),
                Public(isCli ? driver : a.PreferredProviderId), Public(isCli ? a.CliModelId : a.PreferredModelId),
                Public(a.Description), Public(a.Role), grant, a.IsEnabled, a.IsFrozen, a.ReclaimedAtUtc);
        }
    }

    private async Task<string> WriteOnceAsync(CrewPrincipal who, AgentWrite write,
        IReadOnlyList<CliInstallationOption> sources, CancellationToken ct)
    {
        // One key space across all four writes. Store only hashes and the resulting workspace agent ID.
        var route = $"workspaces/{who.WorkspaceId}/agents";
        var body = JsonSerializer.Serialize(write, write.GetType(), HubWire.Json);
        var claim = await operations.TryClaimAsync(who.AgentId, "MCP", route, write.OperationId,
            write.GetType().Name + body, TimeSpan.FromDays(7), ct);
        switch (claim.Outcome)
        {
            case ExternalIdempotencyOutcome.Replay: return claim.ResourceId!;
            case ExternalIdempotencyOutcome.InProgress: throw new HubException(HubError.TurnBusy);
            case ExternalIdempotencyOutcome.Conflict: throw new HubException(HubError.OperationConflict);
        }

        string id;
        try { id = await ApplyAsync(who, write, sources, ct); }
        catch
        {
            await operations.ReleaseAsync(who.AgentId, "MCP", route, write.OperationId, CancellationToken.None);
            throw;
        }
        // A disconnected client must not cause a successful create to be run twice.
        await operations.CompleteAsync(who.AgentId, "MCP", route, write.OperationId, 200, id, CancellationToken.None);
        return id;
    }

    private async Task<string> ApplyAsync(CrewPrincipal who, AgentWrite write,
        IReadOnlyList<CliInstallationOption> sources, CancellationToken ct)
    {
        switch (write)
        {
            case CreateAgent create:
                if (create.Type == "cli" && create.ProviderId == null && sources.Count > 1)
                    throw new HubException(HubError.InvalidRequest);
                var installation = create.Type == "cli"
                    ? sources.FirstOrDefault(i => i.Driver == create.ProviderId || create.ProviderId == null)
                        ?? throw new HubException(HubError.Forbidden)
                    : null;
                var provider = installation == null ? create.ProviderId : null;
                if (create.TaskId is { } task)
                {
                    if (!features.Value.Enabled || create.AllowManage) throw new HubException(HubError.Forbidden);
                    var worker = new CrewWorker
                    {
                        Name = create.DisplayName, RoleTag = "coder", ModelId = create.ModelId,
                        CliDriver = installation?.Driver, TemplateId = create.TemplateId ?? (installation == null ? "general-assistant" : null)
                    };
                    var result = await crew.SpawnAsync(who, task, create.OperationId, [worker],
                        new(provider, create.Description), ct);
                    return result.Spawned.Single().AgentId;
                }
                var resident = await files.CreateManagedAgentAsync(who, new(create.DisplayName,
                    create.Description, create.DisplayName, null, null, create.TemplateId, null, provider,
                    installation == null ? create.ModelId : null, CliInstallationId: installation?.InstallationId,
                    CliModelId: installation != null ? create.ModelId : null), create.AllowManage, ct);
                return resident.AgentId;
            case UpdateAgent update:
                return (await files.PatchManagedAgentAsync(who, update.TargetAgentId, new(update.DisplayName,
                    update.Description, update.ProviderId, update.ModelId, update.AllowManage), ct)).AgentInstanceId;
            case SetAgentState state:
                var patch = state.State switch
                {
                    "pause" => new AgentManagementPatch(Enabled: false),
                    "resume" => new AgentManagementPatch(Enabled: true),
                    "freeze" => new AgentManagementPatch(Frozen: true),
                    "unfreeze" => new AgentManagementPatch(Frozen: false),
                    _ => throw new HubException(HubError.InvalidRequest)
                };
                return (await files.PatchManagedAgentAsync(who, state.TargetAgentId, patch, ct)).AgentInstanceId;
            case ReclaimAgent reclaim:
                if (!features.Value.Enabled) throw new HubException(HubError.Forbidden);
                // The crew service logs the supplied reason. Never forward caller-controlled text to that log.
                var receipt = await crew.ReclaimAsync(who, null, [reclaim.TargetAgentId], "MCP 回收任务队员", false, ct);
                if (receipt.Skipped.Any(s => s.Reason != "AlreadyReclaimed")) throw new HubException(HubError.TurnBusy);
                return reclaim.TargetAgentId;
            default: throw new HubException(HubError.InvalidRequest);
        }
    }
}
