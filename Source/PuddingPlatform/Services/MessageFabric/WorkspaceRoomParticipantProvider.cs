using Microsoft.EntityFrameworkCore;
using PuddingPlatform.Data;
using PuddingCode.Tasks;
using PuddingCode.Models;
using PuddingPlatform.Services;

namespace PuddingPlatform.Services.MessageFabric;

/// <summary>Loads the current room participant set from workspace configuration.</summary>
public sealed class WorkspaceRoomParticipantProvider
{
    private readonly IWorkspaceAgentCatalog _agentCatalog;
    private readonly ExternalAgentDirectory? _externalAgents;

    private readonly IDbContextFactory<PlatformDbContext>? _factory;

    internal async Task<RoomParticipant> ResolveCrewAsync(string ws, string room, string id, MessageEnvelope envelope, CancellationToken ct)
    {
        var task = envelope.Metadata.GetValueOrDefault("task_id");
        var assignment = envelope.Metadata.GetValueOrDefault("assignment_id");
        if (_factory == null || _agentCatalog is not WorkspaceAgentFileService files ||
            await files.CrewManifestAsync(ws, id, ct) is not { Lifecycle: "TaskBound", IsEnabled: true,
                IsFrozen: false, ReclaimedAtUtc: null, BoundTaskId: { } bound, Crew.OwnerId: not null })
            throw new MessageTargetUnavailableException(id);
        await using var db = await _factory.CreateDbContextAsync(ct);
        var key = await db.TaskDispatchOutbox.Where(o => o.WorkspaceId == ws && o.AgentId == id &&
            o.TaskId == task && o.AssignmentId == assignment && db.WorkspaceTasks.Any(t =>
                t.TaskId == task && t.WorkspaceId == ws && t.ActiveAssignmentId == assignment &&
                (t.TaskId == bound || t.ParentTaskId == bound))).Select(o => o.IdempotencyKey).SingleOrDefaultAsync(ct);
        if (key == null || TaskDispatchIds.BuildMessageId(key) != envelope.MessageId)
            throw new MessageTargetUnavailableException(id);
        return new() { ParticipantId = id, RoomId = room, EndpointId = id, Kind = MessageEndpointKinds.Agent };
    }

    public WorkspaceRoomParticipantProvider(IWorkspaceAgentCatalog agentCatalog, ExternalAgentDirectory? externalAgents = null, IDbContextFactory<PlatformDbContext>? factory = null)
    {
        _agentCatalog = agentCatalog;
        _factory = factory;
        _externalAgents = externalAgents;
    }

    public async Task<IReadOnlyList<RoomParticipant>> GetParticipantsAsync(
        string workspaceId,
        string roomId,
        string userId = "system",
        string? userDisplayName = null,
        CancellationToken ct = default)
    {
        var agents = await _agentCatalog.ListAgentsAsync(workspaceId, ct);

        var participants = WorkspaceRoomParticipantResolver.Resolve(
            workspaceId,
            roomId,
            userId,
            userDisplayName,
            agents);
        if (_externalAgents is null)
            return participants;

        var adapters = await _externalAgents.ListAsync(workspaceId, ct);
        return [..participants, ..adapters.Select(adapter => new RoomParticipant
        {
            ParticipantId = adapter.AgentId,
            RoomId = roomId,
            Kind = MessageEndpointKinds.ExternalAgent,
            EndpointId = adapter.AgentId,
            DisplayName = adapter.Name,
            Status = adapter.Online ? "available" : "offline",
        })];
    }
}
