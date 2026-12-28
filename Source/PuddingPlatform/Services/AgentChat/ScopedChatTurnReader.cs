using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PuddingChatScope;
using PuddingCode.Abstractions;
using PuddingCode.Platform;
using PuddingPlatform.Data;

namespace PuddingPlatform.Services.AgentChat;

/// <summary>Recheck queued turns at execution. A card summary is context, never an assignment or a discussion.</summary>
public sealed class ScopedChatTurnReader(
    ISessionRepository sessions, IScopedChatSessionService scoped, IDbContextFactory<PlatformDbContext> factory,
    WorkspaceAgentFileService agents, AgentRuntimeProfileResolver profiles)
{
    public async Task<ScopedChatTurn> ReadAsync(string id, string workspace, string? owner, string agent, bool external, CancellationToken ct)
    {
        var session = await sessions.GetAsync(id, ct);
        if (owner is null || session?.PrincipalId is not { } task ||
            !await scoped.CanAccessAsync(new(workspace, owner, SessionScope.TaskBound, agent, task), id, ChatOperation.Submit, ct))
            throw new UnauthorizedAccessException("Task chat is no longer accessible.");

        await using var db = await factory.CreateDbContextAsync(ct);
        var card = await db.WorkspaceTasks.AsNoTracking()
            .Where(t => t.WorkspaceId == workspace && t.TaskId == task)
            .Select(t => new { t.TaskId, t.Title, t.Status, t.ProgressPercent, t.PreferredAgentId })
            .SingleAsync(ct);
        AgentRuntimeProfile? profile = null;
        if (!external)
        {
            var dto = await agents.GetVisibleAgentAsync(workspace, agent, task, ct)
                ?? await agents.GetAgentAsync(workspace, agent, ct);
            if (dto is null || !dto.IsEnabled || dto.IsFrozen)
                throw new UnauthorizedAccessException("Task chat agent is unavailable.");
            profile = await profiles.BuildProfileAsync(workspace, dto, ct);
        }
        return new(JsonSerializer.Serialize(new { card.TaskId, card.Title, card.Status, card.ProgressPercent },
            JsonSerializerOptions.Web), profile, card.PreferredAgentId == agent);
    }
}

public sealed record ScopedChatTurn(string Summary, AgentRuntimeProfile? Profile, bool IsOwner = false);
