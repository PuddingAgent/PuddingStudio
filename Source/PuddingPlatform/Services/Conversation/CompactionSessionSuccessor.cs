using PuddingCode.Platform;

namespace PuddingPlatform.Services.Conversation;

/// <summary>
/// Owns the storage-side transition from a compacted conversation to its
/// successor. No controller or runtime service may update these three stores
/// independently.
/// </summary>
public sealed class CompactionSessionSuccessor(
    ISessionRepository sessions,
    PlatformApiClient platformApi,
    WorkspaceAgentFileService workspaceAgents,
    SessionRedirectStore redirects,
    ILogger<CompactionSessionSuccessor> logger) : ICompactionSessionSuccessor
{
    private const string CompactionTitlePrefix = "压缩 -";
    private const string UntitledCompactionTitle = "压缩后的新会话";

    public async Task<CompactionSuccessor> CreateAsync(
        CreateCompactionSuccessorCommand command,
        CancellationToken ct)
    {
        var previous = await sessions.GetAsync(
            command.PreviousConversationId,
            ct)
            ?? throw new InvalidOperationException(
                $"Conversation '{command.PreviousConversationId}' does not exist.");

        if (previous.PrincipalKind == "task-chat")
            throw new InvalidOperationException("Task chat cannot switch the resident main conversation.");
        if (previous.WorkspaceId != command.WorkspaceId) throw new InvalidOperationException("Compaction workspace mismatch.");
        var templateId = !string.IsNullOrWhiteSpace(command.SourceTemplateId)
            ? command.SourceTemplateId
            : previous.AgentTemplateId;
        if (string.IsNullOrWhiteSpace(templateId))
        {
            throw new InvalidOperationException(
                $"Agent '{command.AgentId}' has no source template identity for successor creation.");
        }

        var title = BuildSuccessorTitle(previous.Title);
        var created = await sessions.CreateAsync(new SessionRecord
        {
            SessionId = Guid.NewGuid().ToString("N"), WorkspaceId = previous.WorkspaceId,
            ChannelId = previous.ChannelId, OwnerUserId = previous.OwnerUserId, AgentTemplateId = templateId,
            Title = title, Status = SessionStatus.Active,
        }, ct);

        var rebound = await platformApi.RebindMainSessionAsync(
            new RebindMainSessionRequest
            {
                WorkspaceId = command.WorkspaceId,
                PrincipalKind = "agent",
                PrincipalId = command.AgentId,
                SuccessorSessionId = created.SessionId,
            },
            ct)
            ?? throw new InvalidOperationException(
                $"Failed to transfer Agent '{command.AgentId}' main-session ownership to '{created.SessionId}'.");

        // The Controller repository owns canonical Main identity. The Agent
        // manifest mirrors that identity for file-based runtime discovery.
        await workspaceAgents.SetAgentMainSessionAsync(
            command.WorkspaceId,
            command.AgentId,
            rebound.SessionId,
            ct);
        redirects.Register(
            command.WorkspaceId,
            command.AgentId,
            command.PreviousConversationId,
            rebound.SessionId);

        logger.LogInformation(
            "[CompactSuccessor] rebound agent={AgentId} old={OldConversationId} new={NewConversationId}",
            command.AgentId,
            command.PreviousConversationId,
            rebound.SessionId);

        return new CompactionSuccessor(rebound.SessionId, rebound.Title);
    }

    internal static string BuildSuccessorTitle(string? previousTitle)
    {
        var titleBase = previousTitle?.Trim();
        while (!string.IsNullOrWhiteSpace(titleBase)
               && titleBase.StartsWith(CompactionTitlePrefix, StringComparison.Ordinal))
        {
            titleBase = titleBase[CompactionTitlePrefix.Length..].TrimStart();
        }

        return string.IsNullOrWhiteSpace(titleBase)
            ? UntitledCompactionTitle
            : $"{CompactionTitlePrefix} {titleBase}";
    }
}
