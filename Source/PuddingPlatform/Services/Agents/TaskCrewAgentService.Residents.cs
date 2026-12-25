using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using PuddingAgentHub.Contracts;
using PuddingCode.Platform;
using PuddingCode.Tasks;
using PuddingMcpHub;
using PuddingPlatform.Services.AgentChat;
using PuddingPlatform.Services.ExternalApi;
using PuddingPlatform.Services.MessageFabric;

namespace PuddingPlatform.Services.Agents;

public sealed partial class TaskCrewAgentService
{
    public Task<ResidentAgent[]> ListResidentsAsync(CrewPrincipal who, CancellationToken ct) =>
        files.ResidentViewsAsync(who, null, ct);

    private async Task<ResidentAgent> ResidentAsync(CrewPrincipal who, string id, CancellationToken ct) =>
        (await files.ResidentViewsAsync(who, id, ct)).Single();

    private static void Validate(AgentAction action)
    {
        try { action.Validate(); }
        catch (HubException) { throw new CrewException(CrewError.InvalidRequest); }
    }

    public async Task<ResidentCreated> CreateResidentAsync(CrewPrincipal who, string operationId, ResidentProfile profile,
        string? templateId, CancellationToken ct)
    {
        var create = new CreateAgent(profile.DisplayName!, operationId, TemplateId: templateId,
            ProviderId: profile.ProviderId, ModelId: profile.ModelId, Description: profile.Description);
        Validate(create);
        const string method = "manage_agents";
        var route = $"workspaces/{who.WorkspaceId}/residents";
        var operations = new ExternalApiIdempotencyStore(factory);
        var claim = await operations.TryClaimAsync(who.AgentId, method, route, operationId,
            JsonSerializer.Serialize(create, HubWire.Json), TimeSpan.FromDays(7), ct);
        if (claim.Outcome == ExternalIdempotencyOutcome.Replay && claim.ResourceId is { } existing)
            return await CompleteResidentAsync(who, existing, true, ct);
        if (claim.Outcome != ExternalIdempotencyOutcome.Proceed)
            throw new CrewException(CrewError.OperationConflict);

        string id;
        try
        {
            var agent = await files.CreateManagedAgentAsync(who, new(create.DisplayName, create.Description,
                create.DisplayName, null, null, create.TemplateId, null, create.ProviderId, create.ModelId), false, ct);
            id = agent.AgentId;
        }
        catch (Exception ex)
        {
            await operations.ReleaseAsync(who.AgentId, method, route, operationId, CancellationToken.None);
            if (ex is WorkspaceAuditAgentConflictException) throw new CrewException(CrewError.OperationConflict);
            throw;
        }
        // Record the published ID before binding so a retry can repair either write without creating another agent.
        await operations.CompleteAsync(who.AgentId, method, route, operationId, 200, id, CancellationToken.None);
        return await CompleteResidentAsync(who, id, false, ct);
    }

    private async Task<ResidentCreated> CompleteResidentAsync(CrewPrincipal who, string id, bool replay, CancellationToken ct)
    {
        var workspace = who.WorkspaceId;
        var agent = await files.FindChatAgentAsync(workspace, id, ct);
        if (agent is not { IsResident: true }) throw new CrewException(CrewError.Forbidden);
        if (!agent.Identity.Enabled || agent.Identity.Frozen) throw new CrewException(CrewError.OperationConflict);

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var owner = string.IsNullOrWhiteSpace(who.ActorId) ? "single-user" : who.ActorId;
            var main = replay || !string.IsNullOrWhiteSpace(agent.MainSessionId)
                ? await services.GetRequiredService<AgentMainSessionResolver>()
                    .ResolveKnownAsync(workspace, owner, id, agent.MainSessionId, ct)
                : null;
            main ??= await services.GetRequiredService<ISessionRepository>().EnsureMainAsync(workspace, "agent", id,
                agent.TemplateId ?? throw new InvalidOperationException("Resident template missing."), owner, null, ct);
            if (main is not { SessionRole: SessionRole.Main } || string.IsNullOrWhiteSpace(main.SessionId)
                || !AgentMainSessionResolver.IsUsable(main, workspace, owner)
                || (main.AgentInstanceId ?? main.PrincipalId) != id)
                throw new InvalidOperationException("No usable main session for this resident.");

            if (agent.MainSessionId != main.SessionId)
            {
                var bound = await services.GetRequiredService<IAgentMainSessionBinder>()
                    .SetAgentMainSessionAsync(workspace, id, main.SessionId, ct);
                if (bound.MainSessionId != main.SessionId || !WorkspaceRoomParticipantResolver.CanReceiveMessages(bound))
                    throw new InvalidOperationException("Resident is not available after main session binding.");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            throw new ResidentSessionBindingException(id, ex);
        }
        // Binding changes the manifest revision used to fence subsequent archive requests.
        return new(await ResidentAsync(who, id, ct), replay);
    }

    // The tool boundary returns Exception.Message to the caller. Keep storage errors out of the receipt.
    private sealed class ResidentSessionBindingException(string id, Exception cause) : Exception(
        JsonSerializer.Serialize(new
        {
            error = new { code = "MainSessionBindingFailed", agent_id = id,
                message = "智能体已创建，主会话绑定失败。请用相同的 operation_id 和参数重试。" }
        }), cause);

    public async Task<ResidentAgent> UpdateResidentAsync(CrewPrincipal who, string target, ResidentProfile profile,
        bool? allowManage, CancellationToken ct)
    {
        Validate(new UpdateAgent(target, nameof(UpdateResidentAsync), profile.DisplayName, profile.Description,
            profile.ProviderId, profile.ModelId, allowManage));
        await files.PatchManagedAgentAsync(who, target, new(profile.DisplayName, profile.Description,
            profile.ProviderId, profile.ModelId, allowManage), ct, residentOnly: true);
        return await ResidentAsync(who, target, ct);
    }

    public async Task<ResidentAgent> SetResidentStateAsync(CrewPrincipal who, string target, bool enabled, CancellationToken ct)
    {
        Validate(new SetAgentState(target, enabled ? "resume" : "pause", "管理常驻智能体", nameof(SetResidentStateAsync)));
        await files.PatchManagedAgentAsync(who, target, new(Enabled: enabled), ct, residentOnly: true);
        return await ResidentAsync(who, target, ct);
    }

    public async Task<ResidentAgent> ArchiveResidentAsync(CrewPrincipal who, string target, long? expectedRevision,
        CancellationToken ct)
    {
        Validate(new SetAgentState(target, "freeze", "归档常驻智能体", nameof(ArchiveResidentAsync)));
        await files.ArchiveResidentAsync(who, target, expectedRevision, ct);
        return await ResidentAsync(who, target, ct);
    }
}
