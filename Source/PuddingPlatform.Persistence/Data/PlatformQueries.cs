using Microsoft.EntityFrameworkCore;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatform.Data;

// Expose only composable query roots. Callers keep their filters, projections and tracking choices.
// A request resolves all these views to the same scoped platform context.

public interface IWorkspaceQueries
{
    IQueryable<WorkspaceEntity> Workspaces { get; }
}

public interface IWorkspaceAccessQueries : IWorkspaceQueries
{
    IQueryable<AppUserEntity> AppUsers { get; }
    IQueryable<TeamMemberEntity> TeamMembers { get; }
    IQueryable<WorkspaceMemberEntity> WorkspaceMembers { get; }
}

public interface ITaskAssignmentQueries : IWorkspaceAccessQueries
{
    IQueryable<WorkspaceTaskEntity> WorkspaceTasks { get; }
    IQueryable<TaskAssignmentAttemptEntity> TaskAssignmentAttempts { get; }
}

public interface IGoalQueries
{
    IQueryable<GoalRunEntity> GoalRuns { get; }
}

public interface IConversationEventQueries
{
    IQueryable<ConversationEventEntity> ConversationEvents { get; }
}

public interface IConversationHistoryQueries : IConversationEventQueries
{
    IQueryable<ChatMessageEntity> ChatMessages { get; }
}

public interface ISessionHistoryQueries : IConversationHistoryQueries
{
    IQueryable<SessionSubAgentEntity> SessionSubAgents { get; }
}

public interface IRunActivityQueries : IConversationEventQueries
{
    IQueryable<ExecutionRunEntity> ExecutionRuns { get; }
}

public interface IConversationActivityQueries : IRunActivityQueries, IConversationHistoryQueries
{
    IQueryable<ChatExecutionCommandEntity> ChatExecutionCommands { get; }
    IQueryable<ConversationHeadEntity> ConversationHeads { get; }
}

public interface IChannelDeliveryQueries
{
    IQueryable<RoomMessageEntity> RoomMessages { get; }
    IQueryable<MessageDeliveryEntity> MessageDeliveries { get; }
}

public interface IChannelQueueQueries : IChannelDeliveryQueries
{
    IQueryable<ChatExecutionCommandEntity> ChatExecutionCommands { get; }
}

public interface IMessageQueueQueries : IChannelQueueQueries
{
    IQueryable<ChatMessageEntity> ChatMessages { get; }
}

public interface IExternalAgentChatQueries : IChannelDeliveryQueries, IWorkspaceAccessQueries
{
    IQueryable<ExternalAgentDelegationResultEntity> ExternalAgentDelegationResults { get; }
}

public interface IEventDiagnosticsQueries : IWorkspaceAccessQueries
{
    IQueryable<EventQueueEntity> EventQueue { get; }
}

public interface IUsageQueries : IWorkspaceAccessQueries
{
    IQueryable<TokenUsageEventEntity> TokenUsageInRange(string? fromText, string? toText);
    IQueryable<TokenUsageStatsEntity> TokenUsageStats { get; }
    IQueryable<TokenUsageEventEntity> TokenUsageEvents { get; }
    IQueryable<ContextLayerMetricEventEntity> ContextLayerMetricEvents { get; }
}

public interface ISkillPackageQueries
{
    IQueryable<SkillPackageEntity> SkillPackages { get; }
}

public partial class PlatformDbContext :
    ITaskAssignmentQueries,
    IGoalQueries,
    ISessionHistoryQueries,
    IConversationActivityQueries,
    IMessageQueueQueries,
    IExternalAgentChatQueries,
    IEventDiagnosticsQueries,
    IUsageQueries,
    ISkillPackageQueries
{
    IQueryable<WorkspaceEntity> IWorkspaceQueries.Workspaces => Workspaces;
    IQueryable<AppUserEntity> IWorkspaceAccessQueries.AppUsers => AppUsers;
    IQueryable<TeamMemberEntity> IWorkspaceAccessQueries.TeamMembers => TeamMembers;
    IQueryable<WorkspaceMemberEntity> IWorkspaceAccessQueries.WorkspaceMembers => WorkspaceMembers;
    IQueryable<WorkspaceTaskEntity> ITaskAssignmentQueries.WorkspaceTasks => WorkspaceTasks;
    IQueryable<TaskAssignmentAttemptEntity> ITaskAssignmentQueries.TaskAssignmentAttempts => TaskAssignmentAttempts;
    IQueryable<GoalRunEntity> IGoalQueries.GoalRuns => GoalRuns;
    IQueryable<ConversationEventEntity> IConversationEventQueries.ConversationEvents => ConversationEvents;
    IQueryable<ChatMessageEntity> IConversationHistoryQueries.ChatMessages => ChatMessages;
    IQueryable<SessionSubAgentEntity> ISessionHistoryQueries.SessionSubAgents => SessionSubAgents;
    IQueryable<ExecutionRunEntity> IRunActivityQueries.ExecutionRuns => ExecutionRuns;
    IQueryable<ChatExecutionCommandEntity> IConversationActivityQueries.ChatExecutionCommands => ChatExecutionCommands;
    IQueryable<ConversationHeadEntity> IConversationActivityQueries.ConversationHeads => ConversationHeads;
    IQueryable<RoomMessageEntity> IChannelDeliveryQueries.RoomMessages => RoomMessages;
    IQueryable<MessageDeliveryEntity> IChannelDeliveryQueries.MessageDeliveries => MessageDeliveries;
    IQueryable<ChatExecutionCommandEntity> IChannelQueueQueries.ChatExecutionCommands => ChatExecutionCommands;
    IQueryable<ChatMessageEntity> IMessageQueueQueries.ChatMessages => ChatMessages;
    IQueryable<ExternalAgentDelegationResultEntity> IExternalAgentChatQueries.ExternalAgentDelegationResults => ExternalAgentDelegationResults;
    IQueryable<EventQueueEntity> IEventDiagnosticsQueries.EventQueue => EventQueue;
    IQueryable<TokenUsageEventEntity> IUsageQueries.TokenUsageInRange(string? fromText, string? toText) =>
        TokenUsageEvents
            .FromSqlInterpolated($"""
                SELECT * FROM "TokenUsageEvents"
                WHERE ("OccurredAtUtc" >= {fromText} OR {fromText} IS NULL)
                  AND ("OccurredAtUtc" <= {toText} OR {toText} IS NULL)
                """);

    IQueryable<TokenUsageStatsEntity> IUsageQueries.TokenUsageStats => TokenUsageStats;
    IQueryable<TokenUsageEventEntity> IUsageQueries.TokenUsageEvents => TokenUsageEvents;
    IQueryable<ContextLayerMetricEventEntity> IUsageQueries.ContextLayerMetricEvents => ContextLayerMetricEvents;
    IQueryable<SkillPackageEntity> ISkillPackageQueries.SkillPackages => SkillPackages;
}
