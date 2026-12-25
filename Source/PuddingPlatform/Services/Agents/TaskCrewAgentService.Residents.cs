using System.Text.Json;
using PuddingAgentHub.Contracts;
using PuddingCode.Tasks;
using PuddingMcpHub;
using PuddingPlatform.Services.ExternalApi;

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
            return new(await ResidentAsync(who, existing, ct), true);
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
        // A disconnect after publication must never release the claim and repeat the create.
        await operations.CompleteAsync(who.AgentId, method, route, operationId, 200, id, CancellationToken.None);
        return new(await ResidentAsync(who, id, ct), false);
    }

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
