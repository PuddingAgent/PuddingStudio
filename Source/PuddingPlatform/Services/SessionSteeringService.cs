using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PuddingCode.Abstractions;
using PuddingCode.Runtime;
using System.Text.Json;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Services;

public sealed record CreateSessionSteeringMessage(
    string WorkspaceId,
    string SessionId,
    string TargetTurnId,
    string? AgentId,
    string MessageText,
    string? SourceQueueItemId,
    string? CreatedBy,
    int Priority = PeerSteerPlanner.HumanPriority,
    string SourceKind = "human",
    string? SourceAgentId = null,
    string SteerMode = "soft",
    IReadOnlyList<string>? ArtifactRefs = null);

/// <summary>
/// Durable store for user steering messages that should be injected into a running Agent loop.
/// </summary>
public sealed class SessionSteeringService : ISessionSteeringService
{
    private readonly IDbContextFactory<PlatformDbContext> _dbFactory;
    private readonly ILogger<SessionSteeringService> _logger;
    private static readonly TimeSpan PendingTtl = TimeSpan.FromMinutes(30);

    public SessionSteeringService(
        IDbContextFactory<PlatformDbContext> dbFactory,
        ILogger<SessionSteeringService> logger)
    {
        _dbFactory = dbFactory;
        _logger = logger;
    }

    public async Task<SessionSteeringMessageEntity> CreateAsync(
        CreateSessionSteeringMessage request,
        CancellationToken ct = default)
    {
        var text = request.MessageText.Trim();
        if (string.IsNullOrWhiteSpace(text))
            throw new ArgumentException("Steering message cannot be empty.", nameof(request));
        if (string.IsNullOrWhiteSpace(request.TargetTurnId))
            throw new ArgumentException("Steering target turn cannot be empty.", nameof(request));
        if (request.SteerMode != "soft" || request.SourceKind is not ("human" or "parent_agent" or "peer_agent") ||
            request.SourceKind == "peer_agent" && string.IsNullOrWhiteSpace(request.SourceAgentId))
            throw new ArgumentException("Invalid steering source or mode.", nameof(request));

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var sourceQueueItemId = string.IsNullOrWhiteSpace(request.SourceQueueItemId)
            ? null
            : request.SourceQueueItemId.Trim();
        if (sourceQueueItemId is not null)
        {
            var existing = await db.SessionSteeringMessages
                .AsNoTracking()
                .Where(item => item.WorkspaceId == request.WorkspaceId
                    && item.SessionId == request.SessionId
                    && item.TargetTurnId == request.TargetTurnId
                    && item.SourceKind == request.SourceKind && item.SourceAgentId == request.SourceAgentId
                    && item.SourceQueueItemId == sourceQueueItemId
                    && (item.Status == SessionSteeringStatuses.Pending
                        || item.Status == SessionSteeringStatuses.Consumed))
                .OrderBy(item => item.Id)
                .FirstOrDefaultAsync(ct);
            if (existing is not null)
                return existing;
        }

        var entity = new SessionSteeringMessageEntity
        {
            SteeringId = Guid.NewGuid().ToString("N"),
            WorkspaceId = request.WorkspaceId,
            SessionId = request.SessionId,
            TargetTurnId = request.TargetTurnId.Trim(),
            AgentId = string.IsNullOrWhiteSpace(request.AgentId) ? null : request.AgentId.Trim(),
            SourceQueueItemId = sourceQueueItemId,
            MessageText = text,
            SourceKind = request.SourceKind,
            SourceAgentId = request.SourceAgentId,
            SteerMode = request.SteerMode,
            ArtifactRefsJson = request.ArtifactRefs == null ? null : JsonSerializer.Serialize(request.ArtifactRefs),
            Priority = request.SourceKind switch
            {
                "peer_agent" => PeerSteerPlanner.PeerPriority,
                "parent_agent" => PeerSteerPlanner.ParentPriority,
                _ => Math.Clamp(request.Priority, PeerSteerPlanner.HumanPriority, 1000)
            },
            CreatedBy = string.IsNullOrWhiteSpace(request.CreatedBy) ? null : request.CreatedBy.Trim(),
            CreatedAtUtc = DateTimeOffset.UtcNow,
            Status = SessionSteeringStatuses.Pending,
        };
        db.SessionSteeringMessages.Add(entity);
        await db.SaveChangesAsync(ct);
        return entity;
    }

    /// <inheritdoc />
    public async Task<SessionSteeringEnqueueResult> EnqueueAsync(
        SessionSteeringEnqueueRequest request,
        CancellationToken ct = default)
    {
        // 复用 CreateAsync 的校验与幂等逻辑：空正文 / 空 turn 直接报错（不静默丢弃），
        // SourceQueueItemId 命中既有条目时返回它而不是新建。
        var entity = await CreateAsync(new CreateSessionSteeringMessage(
            WorkspaceId: request.WorkspaceId,
            SessionId: request.SessionId,
            TargetTurnId: request.TargetTurnId,
            AgentId: request.AgentId,
            MessageText: request.MessageText,
            SourceQueueItemId: request.SourceQueueItemId,
            CreatedBy: request.CreatedBy,
            Priority: request.Priority, SourceKind: request.SourceKind, SourceAgentId: request.SourceAgentId,
            SteerMode: request.SteerMode, ArtifactRefs: request.ArtifactRefs), ct);

        return new SessionSteeringEnqueueResult(
            entity.SteeringId,
            entity.Status,
            entity.CreatedAtUtc);
    }

    public async Task<ConsumedSessionSteeringMessage?> ConsumeNextAsync(
        string sessionId,
        string? agentId,
        string targetTurnId,
        int round,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(targetTurnId))
            return null;

        var now = DateTimeOffset.UtcNow;
        var expiresBefore = now - PendingTtl;
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var candidates = await db.SessionSteeringMessages
            .Where(m => m.SessionId == sessionId
                && m.Status == SessionSteeringStatuses.Pending)
            .ToListAsync(ct);

        var expired = candidates
            .Where(m => m.CreatedAtUtc < expiresBefore)
            .ToList();
        if (expired.Count > 0)
        {
            foreach (var item in expired)
            {
                item.Status = SessionSteeringStatuses.Expired;
                item.ExpiredAtUtc = now;
            }
            await db.SaveChangesAsync(ct);
        }

        var normalizedAgentId = string.IsNullOrWhiteSpace(agentId) ? null : agentId.Trim();
        var normalizedTargetTurnId = targetTurnId.Trim();
        var pending = candidates
            .Where(m => m.Status == SessionSteeringStatuses.Pending
                && m.TargetTurnId == normalizedTargetTurnId
                && (m.AgentId == null || m.AgentId == normalizedAgentId))
            .OrderByDescending(m => m.Priority)
            .ThenBy(m => m.CreatedAtUtc)
            .FirstOrDefault();

        if (pending is null)
            return null;

        pending.Status = SessionSteeringStatuses.Consumed;
        pending.ConsumedAtUtc = now;
        pending.ConsumedRound = round;
        await db.SaveChangesAsync(ct);

        _logger.LogInformation(
            "[SessionSteering] Consumed steering={SteeringId} session={Session} turn={Turn} agent={Agent} round={Round}",
            pending.SteeringId,
            pending.SessionId,
            pending.TargetTurnId,
            pending.AgentId ?? "(any)",
            round);

        return new ConsumedSessionSteeringMessage(
            pending.SteeringId,
            pending.WorkspaceId,
            pending.SessionId,
            pending.TargetTurnId,
            pending.AgentId,
            pending.MessageText,
            pending.Priority,
            pending.CreatedAtUtc,
            now,
            round, pending.SourceKind, pending.SourceAgentId, pending.SteerMode,
            pending.ArtifactRefsJson == null ? null : JsonSerializer.Deserialize<string[]>(pending.ArtifactRefsJson));
    }
}
