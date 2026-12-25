using Microsoft.EntityFrameworkCore;
using PuddingAgentHub;
using PuddingAgentHub.Contracts;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Models;
using PuddingCode.Observability;
using PuddingCode.Platform;
using PuddingCode.Tasks;
using PuddingMcpHub;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Services.MessageFabric;

/// <summary>Resolve the same actor-owned main sessions and CLI installations as Studio Chat.</summary>
public interface ILocalHubContact
{
    Task<string?> DriverAsync(string workspace, string actor, string agent, CancellationToken ct);
}

public sealed class LocalHubBackend(IServiceScopeFactory scopes, PuddingDataPaths paths, IRuntimeActivitySink activities)
    : IExternalHubBackend
{
    public const string Room = "local-mcp";

    public async Task<HubDirectory> DirectoryAsync(ExternalAgentBinding binding, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<PlatformDbContext>();
        var ws = binding.WorkspaceId;
        var actor = binding.ActorId;
        if (await WorkspaceAccessQuery.FindUserTypeAsync(db, ws, actor, WorkspaceAccessPolicy.Manage, ct) == null)
            throw new UnauthorizedAccessException();
        var workspace = await db.Workspaces.AsNoTracking()
            .SingleOrDefaultAsync(w => w.WorkspaceId == ws && w.IsEnabled && !w.IsFrozen, ct)
            ?? throw new UnauthorizedAccessException();
        var agents = await sp.GetRequiredService<IWorkspaceAgentCatalog>().ListAgentsAsync(ws, ct);
        var contacts = sp.GetRequiredService<ILocalHubContact>();
        var peers = new List<HubPeer>();
        foreach (var agent in agents.Where(a => a.IsEnabled && !a.IsFrozen && !string.IsNullOrWhiteSpace(a.MainSessionId)))
        {
            if (await contacts.DriverAsync(ws, actor, agent.AgentId, ct) is not { } driver) continue;
            peers.Add(new(new(ws, actor, agent.AgentId), agent.DisplayName ?? agent.Name,
                agent.Role ?? "Service", driver, true));
        }
        var fleet = await sp.GetRequiredService<IFleetStatusReader>().ReadWorkspaceAsync(
            new(ws, binding.AgentId, actor, false, null, peers.Select(p => p.Identity.AgentId).ToHashSet()), ct);
        return new(workspace.Name, workspace.ProjectBasePath ?? paths.WorkspaceRoot(ws), peers,
            fleet.Agents.ToDictionary(a => a.AgentId, a => a.Status));
    }

    public async Task<bool> AlreadySentAsync(ExternalAgentBinding binding, HubDispatch message, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        var previous = await (from m in db.RoomMessages.AsNoTracking()
            join d in db.MessageDeliveries on m.MessageId equals d.MessageId
            where m.MessageId == message.MessageId && m.RoomId == Room && m.WorkspaceId == binding.WorkspaceId
               && m.FromId == binding.AgentId && m.FromKind == MessageEndpointKinds.ExternalAgent
               && d.WorkspaceId == binding.WorkspaceId && d.TargetKind == MessageEndpointKinds.Agent
            select new { d.TargetId, m.Content, m.ConversationId }).SingleOrDefaultAsync(ct);
        if (previous == null) return false;
        if (previous.TargetId != message.To || previous.Content != message.Text || previous.ConversationId != message.TaskId)
            throw new HubException(HubError.OperationConflict);
        return true;
    }

    public async Task DispatchAsync(ExternalAgentBinding binding, HubDispatch message, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var ws = binding.WorkspaceId;
        if (message.TaskId != null && !await services.GetRequiredService<PlatformDbContext>().WorkspaceTasks
            .AnyAsync(t => t.WorkspaceId == ws && t.TaskId == message.TaskId, ct))
            throw new HubException(HubError.TaskNotFound);
        try
        {
            await services.GetRequiredService<IMessageSystem>().SendAsync(new MessageEnvelope
            {
                MessageId = message.MessageId, RoomId = Room, CorrelationId = message.MessageId,
                CausationId = message.MessageId, ConversationId = message.TaskId,
                From = new() { Kind = MessageEndpointKinds.ExternalAgent, Id = binding.AgentId,
                    WorkspaceId = ws, DisplayName = binding.DisplayName },
                To = [new() { Kind = MessageEndpointKinds.Agent, WorkspaceId = ws, Id = message.To }],
                Audience = MessageAudiences.Direct, Visibility = MessageVisibilities.Private,
                ContentType = MessageContentTypes.Text, Content = message.Text,
                Metadata = new Dictionary<string, string>
                {
                    ["source"] = "local_mcp", ["intent"] = MessageIntents.Ask,
                    [MessageDeliveryPolicy.RequiresResponseMetadataKey] = "true",
                    [MessageDeliveryPolicy.CanonicalTurnMetadataKey] = "true"
                }
            }, ct);
        }
        catch (MessageTargetUnavailableException) { throw new HubException(HubError.Forbidden); }
    }

    public async Task<object> ExecuteAsync(ExternalAgentBinding binding, HubAction request, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        if (request is AgentAction agent)
            return await scope.ServiceProvider.GetRequiredService<LocalHubAgentActions>().ExecuteAsync(binding, agent, ct);
        return await scope.ServiceProvider.GetRequiredService<LocalHubActions>().ExecuteAsync(binding, request, ct);
    }

    public Task AuditAsync(HubAudit audit, CancellationToken ct)
    {
        var e = audit.Event;
        return activities.RecordAsync(new RuntimeActivity
        {
            ActivityId = e.Id, Component = "studio.hub", Operation = audit.Tool, Status = audit.Status,
            Trace = RuntimeTraceContext.CreateNew(workspaceId: e.Actor.WorkspaceId,
                correlationId: e.RootCauseId.Length <= 64 ? e.RootCauseId : e.Id),
            StartedAtUtc = e.OccurredAt.AddMilliseconds(-audit.DurationMs), EndedAtUtc = e.OccurredAt,
            DurationMs = audit.DurationMs, Summary = $"{e.Actor.AgentId} {audit.Tool} {audit.Target}",
            Metadata = new Dictionary<string, string> { ["agentId"] = e.Actor.AgentId,
                ["operationId"] = audit.OperationId, ["kind"] = e.Kind.ToString(), ["target"] = audit.Target ?? "" }
        }, ct);
    }

    // Projection is retried by ConversationReplyProjectionWorker until the append is durable.
    public static async Task ProjectAsync(PlatformDbContext db, IServiceProvider services, ChatExecutionCommandEntity command,
        string recipient, string requestId, string text, CancellationToken ct)
    {
        var binding = services.GetRequiredService<ExternalAgentBindingStore>().Find(command.WorkspaceId, recipient);
        if (binding == null) throw new MessageTargetUnavailableException(recipient);
        var sent = await (from m in db.RoomMessages.AsNoTracking()
            join d in db.MessageDeliveries on m.MessageId equals d.MessageId
            where m.WorkspaceId == binding.WorkspaceId && m.RoomId == Room && m.FromId == recipient
               && m.FromKind == MessageEndpointKinds.ExternalAgent && m.MessageId == requestId
               && d.WorkspaceId == binding.WorkspaceId && d.TargetId == command.AgentInstanceId
               && d.TargetKind == MessageEndpointKinds.Agent && d.HandlingMode == MessageDeliveryHandlingModes.Execute
            select new { m.ConversationId }).SingleOrDefaultAsync(ct);
        if (sent == null) throw new MessageTargetUnavailableException(recipient);
        await services.GetRequiredService<HubInboxCoordinator>().AppendAsync(
            new("reply-" + requestId, binding.WorkspaceId, recipient, command.AgentInstanceId,
                text, requestId, DateTimeOffset.UtcNow, sent.ConversationId), ct);
    }
}
