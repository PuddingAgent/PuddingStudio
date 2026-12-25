using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PuddingCode.Abstractions;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Dtos;
using PuddingPlatform.Services.AgentChat;
using PuddingPlatform.Services.MessageFabric;

namespace PuddingPlatform.Services;

/// <summary>
/// Builds the agent messaging roster from workspace agent configuration.
/// </summary>
public sealed class WorkspaceAgentRosterProvider(
    IWorkspaceAgentCatalog agentCatalog,
    ExternalAgentDirectory? externalAgents = null,
    IWorkspaceCliInstallations? installations = null,
    AgentMainSessionResolver? mainSessions = null,
    IDbContextFactory<PlatformDbContext>? dbFactory = null,
    ILogger<WorkspaceAgentRosterProvider>? logger = null) : IAgentRosterProvider
{
    // Direct installations predate manifest bindings and belong to the single-user Studio account.
    private const string StudioActor = "admin";

    /// <inheritdoc />
    public async Task<IReadOnlyList<AgentRosterItem>> ListAgentsAsync(
        string workspaceId,
        string roomId,
        bool includeBusy,
        bool includeFrozen,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(workspaceId))
        {
            return [];
        }

        var agents = await agentCatalog.ListAgentsAsync(workspaceId, ct);
        var sources = new Dictionary<string, IReadOnlyList<CliInstallationOption>>(StringComparer.Ordinal);
        var visible = agents
            .Where(agent => agent.ChatIdentity().IsResident && agent.IsEnabled)
            .Where(agent => includeFrozen || !agent.IsFrozen)
            .Select(ResolveSource)
            .ToArray();
        var busy = await LoadBusyAgentsAsync(workspaceId, visible, includeBusy, ct);
        var native = visible
            .Select(agent =>
            {
                var isBusy = busy.TryGetValue(agent.AgentId, out var taskId);
                return MapAgent(agent, isBusy, taskId);
            })
            .Where(agent => includeBusy || agent.Status != "busy");
        var adapters = externalAgents is null ? [] : await externalAgents.ListAsync(workspaceId, ct);
        return native.Concat(adapters.Select(adapter => new AgentRosterItem(
                adapter.AgentId, adapter.Name, $"agent:{adapter.AgentId}", adapter.Online ? "idle" : "offline",
                true, ["external-adapter"], null)))
            .OrderBy(agent => agent.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(agent => agent.AgentId, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        WorkspaceAgentDto ResolveSource(WorkspaceAgentDto agent)
        {
            if (installations is null || !string.IsNullOrWhiteSpace(agent.CliDriver))
                return agent;

            var actor = agent.CliActorId ?? StudioActor;
            if (!sources.TryGetValue(actor, out var options))
            {
                try
                {
                    options = installations.List(workspaceId, actor);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
                {
                    logger?.LogWarning(ex, "Cannot resolve CLI installations for workspace {WorkspaceId}", workspaceId);
                    options = [];
                }
                sources[actor] = options;
            }

            var source = agent.CliInstallationId is { } id
                ? options.FirstOrDefault(i => i.InstallationId == id)
                : options.FirstOrDefault(i => i.AgentId == agent.AgentId);
            return source is null ? agent : agent with { CliDriver = source.Driver, CliInstallationId = source.InstallationId };
        }
    }

    private static bool IsCli(WorkspaceAgentDto agent) =>
        !string.IsNullOrWhiteSpace(agent.CliInstallationId) || !string.IsNullOrWhiteSpace(agent.CliDriver);

    private async Task<Dictionary<string, string?>> LoadBusyAgentsAsync(
        string workspaceId, WorkspaceAgentDto[] agents, bool includeTasks, CancellationToken ct)
    {
        var busy = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (mainSessions is null || dbFactory is null)
            return busy;

        var sessions = new Dictionary<string, SessionRecord>(StringComparer.Ordinal);
        foreach (var agent in agents.Where(a => !a.IsFrozen && IsCli(a)))
        {
            var session = await mainSessions.ResolveKnownAsync(
                workspaceId, agent.CliActorId ?? StudioActor, agent.AgentId, agent.MainSessionId, ct);
            if (session is { SessionRole: SessionRole.Main } &&
                (session.PrincipalId ?? session.AgentInstanceId) == agent.AgentId)
                sessions[agent.AgentId] = session;
        }
        if (sessions.Count == 0)
            return busy;

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var heads = await AgentRunProjectionService.LoadEventHeadsAsync(
            db, sessions.Values.Select(s => s.SessionId).ToArray(), ct, workspaceId);
        foreach (var (agentId, session) in sessions)
        {
            var head = heads[session.SessionId].Lifecycle;
            if (head is null || AgentRunProjectionService.MapStatus(session.Status, head) != "running")
                continue;

            busy[agentId] = includeTasks && !string.IsNullOrWhiteSpace(head.RunId)
                ? await AgentRunProjectionService.LoadTaskIdAsync(db, workspaceId, session.SessionId, head, ct)
                : null;
        }
        return busy;
    }

    private static AgentRosterItem MapAgent(WorkspaceAgentDto agent, bool busy, string? taskId)
    {
        var capabilities = new List<string>();
        if (!string.IsNullOrWhiteSpace(agent.SourceTemplateId))
        {
            capabilities.Add($"template:{agent.SourceTemplateId}");
        }

        if (IsCli(agent))
        {
            if (!string.IsNullOrWhiteSpace(agent.CliDriver))
                capabilities.Add($"cli:{agent.CliDriver.Trim()}");
            if (!string.IsNullOrWhiteSpace(agent.CliModelId))
                capabilities.Add($"cli-model:{agent.CliModelId.Trim()}");
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(agent.PreferredProviderId))
                capabilities.Add($"provider:{agent.PreferredProviderId}");
            if (!string.IsNullOrWhiteSpace(agent.PreferredModelId))
                capabilities.Add($"model:{agent.PreferredModelId}");
        }

        return new AgentRosterItem(
            AgentId: agent.AgentId,
            DisplayName: agent.DisplayName ?? agent.Name,
            Address: $"agent:{agent.AgentId}",
            Status: agent.IsFrozen ? "frozen" : busy ? "busy" : "idle",
            CanReceiveMessages: WorkspaceRoomParticipantResolver.CanReceiveMessages(agent),
            Capabilities: capabilities,
            CurrentTask: taskId,
            Description: string.IsNullOrWhiteSpace(agent.Description) ? null : agent.Description.Trim());
    }
}
