using Microsoft.EntityFrameworkCore;
using PuddingCode.Abstractions;
using PuddingCode.Platform;
using PuddingPlatform.Services;
using PuddingPlatform.Services.AgentChat;
using PuddingPlatform.Services.Execution;
using PuddingPlatform.Services.MessageFabric;
using PuddingPlatform.Services.Models;
using PuddingPlatform.Services.Orchestration;
using PuddingPlatform.Services.Pipelines;
using PuddingPlatform.Services.ExternalApi;
using PuddingPlatform.Services.Files;
using PuddingPlatform.Services.Goals;
using PuddingPlatform.Services.ExecutionBudgets;
using PuddingPlatform.Services.Reviews;
using PuddingPlatform.Services.Plugins;
using PuddingPlatform.Services.Eventing;
using PuddingPlatform.Services.Security;
using PuddingPlatform.Services.Scheduling;
using PuddingPlatform.Services.Tasks;
using PuddingPlatform.Services.TaskPlanning;
using PuddingPlatform.Services.Todo;

namespace PuddingPlatform.Data;

public static class PlatformSchemaInitializer
{
    public static async Task InitializeAsync(IServiceProvider services, IServiceProvider root,
        Action<string> markSchema, Func<bool> canRecoverPriorLeases, CancellationToken cancellationToken)
    {
        var platformDb = services.GetRequiredService<PlatformDbContext>();
        var schemaLogger = services
            .GetRequiredService<ILoggerFactory>()
            .CreateLogger("PlatformSchema");

        markSchema("EnsureCreated");
        await platformDb.Database.EnsureCreatedAsync(cancellationToken);
        markSchema(nameof(AppUserSchemaBootstrapper));
        await AppUserSchemaBootstrapper.EnsureCreatedAsync(platformDb, schemaLogger, cancellationToken);
        await PuddingPlatform.Services.Mobile.MobileSchema.EnsureAsync(platformDb, cancellationToken);
        markSchema(nameof(WorkspaceSchemaBootstrapper));
        await WorkspaceSchemaBootstrapper.EnsureCreatedAsync(platformDb, schemaLogger, cancellationToken);
        markSchema(nameof(WorkspaceModelPoolSchemaBootstrapper));
        await WorkspaceModelPoolSchemaBootstrapper.EnsureCreatedAsync(platformDb, schemaLogger, cancellationToken);
        if (root.GetService<PuddingCode.Runtime.IWorkspaceProjectRootCache>() is { } projectRootCache)
        {
            var workspacePaths = await platformDb.Workspaces
                .AsNoTracking()
                .Select(w => new { w.WorkspaceId, w.ProjectBasePath })
                .ToListAsync(cancellationToken);
            projectRootCache.ReplaceAll(workspacePaths.ToDictionary(
                x => x.WorkspaceId,
                x => x.ProjectBasePath,
                StringComparer.OrdinalIgnoreCase));
        }
        markSchema(nameof(TokenUsageSchemaBootstrapper));
        await TokenUsageSchemaBootstrapper.EnsureCreatedAsync(platformDb, schemaLogger, cancellationToken);
        markSchema(nameof(ConversationCommandSchemaBootstrapper));
        await ConversationCommandSchemaBootstrapper.EnsureCreatedAsync(platformDb, schemaLogger, cancellationToken);
        markSchema(nameof(ChatMessageSchemaBootstrapper));
        await ChatMessageSchemaBootstrapper.EnsureCreatedAsync(platformDb, schemaLogger, cancellationToken);
        await PuddingPlatform.Data.Entities.AgentUserQuestionEntity.EnsureCreatedAsync(platformDb, cancellationToken);
        markSchema(nameof(ConversationReadModelSchemaBootstrapper));
        await ConversationReadModelSchemaBootstrapper.EnsureCreatedAsync(platformDb, schemaLogger, cancellationToken);
        markSchema(nameof(SessionSteeringSchemaBootstrapper));
        await SessionSteeringSchemaBootstrapper.EnsureCreatedAsync(platformDb, schemaLogger, cancellationToken);
        markSchema(nameof(ExecutionRunSchemaBootstrapper));
        await ExecutionRunSchemaBootstrapper.EnsureCreatedAsync(platformDb, schemaLogger, cancellationToken);
        // Only a new exclusive Core can know that the previous local worker
        // is gone. Embedded hosts and online initialization must not reclaim it.
        if (canRecoverPriorLeases())
        {
            var expired = await SqliteExecutionLeaseStore.ExpirePriorCliLeasesAsync(
                platformDb, ChatExecutionWorker.WorkerId, cancellationToken);
            if (expired > 0)
                schemaLogger.LogInformation("Released {Count} interrupted CLI peer turns for reconciliation", expired);
        }
        markSchema(nameof(SubAgentRunSchemaBootstrapper));
        await SubAgentRunSchemaBootstrapper.EnsureCreatedAsync(platformDb, schemaLogger, cancellationToken);
        markSchema(nameof(SessionSubAgentIdentitySchemaBootstrapper));
        await SessionSubAgentIdentitySchemaBootstrapper.EnsureCreatedAsync(platformDb, schemaLogger, cancellationToken);
        markSchema(nameof(AgentPoolSchemaBootstrapper));
        await AgentPoolSchemaBootstrapper.EnsureCreatedAsync(platformDb, schemaLogger, cancellationToken);
        markSchema(nameof(MessageFabricSchemaBootstrapper));
        await MessageFabricSchemaBootstrapper.EnsureCreatedAsync(platformDb, schemaLogger, cancellationToken);
        markSchema(nameof(ConnectorStreamProjectionSchemaBootstrapper));
        await ConnectorStreamProjectionSchemaBootstrapper.EnsureCreatedAsync(platformDb, schemaLogger, cancellationToken);
        markSchema(nameof(AgentOrchestrationSchemaBootstrapper));
        await AgentOrchestrationSchemaBootstrapper.EnsureCreatedAsync(platformDb, schemaLogger, cancellationToken);
        markSchema(nameof(TaskPipelineSchemaBootstrapper));
        await TaskPipelineSchemaBootstrapper.EnsureCreatedAsync(platformDb, schemaLogger, cancellationToken);
        markSchema(nameof(TaskDispatchSchemaBootstrapper));
        await TaskDispatchSchemaBootstrapper.EnsureCreatedAsync(platformDb, schemaLogger, cancellationToken);
        markSchema(nameof(WorkspaceTaskSchemaBootstrapper));
        await WorkspaceTaskSchemaBootstrapper.EnsureCreatedAsync(platformDb, schemaLogger, cancellationToken);
        markSchema(nameof(TaskPlanningSchemaBootstrapper));
        await TaskPlanningSchemaBootstrapper.EnsureCreatedAsync(platformDb, schemaLogger, cancellationToken);
        markSchema(nameof(GoalSchemaBootstrapper));
        await GoalSchemaBootstrapper.EnsureCreatedAsync(platformDb, schemaLogger, cancellationToken);
        markSchema(nameof(ExecutionBudgetSchemaBootstrapper));
        await ExecutionBudgetSchemaBootstrapper.EnsureCreatedAsync(platformDb, schemaLogger, cancellationToken);
        await services.GetRequiredService<ExecutionBudgetReconciler>().ReconcileAsync(cancellationToken);
        markSchema(nameof(ReviewJobSchemaBootstrapper));
        await ReviewJobSchemaBootstrapper.EnsureCreatedAsync(platformDb, schemaLogger, cancellationToken);
        markSchema(nameof(PluginJobSchemaBootstrapper));
        await PluginJobSchemaBootstrapper.EnsureCreatedAsync(platformDb, schemaLogger, cancellationToken);
        markSchema(nameof(EventSubscriptionSchemaBootstrapper));
        await EventSubscriptionSchemaBootstrapper.EnsureCreatedAsync(platformDb, schemaLogger, cancellationToken);
        markSchema(nameof(PluginArchiveSchemaBootstrapper));
        await PluginArchiveSchemaBootstrapper.EnsureCreatedAsync(platformDb, schemaLogger, cancellationToken);
        markSchema(nameof(WorkspaceArtifactSchemaBootstrapper));
        await WorkspaceArtifactSchemaBootstrapper.EnsureCreatedAsync(platformDb, schemaLogger, cancellationToken);
        markSchema(nameof(TodoSchemaBootstrapper));
        await TodoSchemaBootstrapper.EnsureCreatedAsync(platformDb, schemaLogger, cancellationToken);
        markSchema(nameof(TaskSchedulingSchemaBootstrapper));
        await TaskSchedulingSchemaBootstrapper.EnsureCreatedAsync(platformDb, schemaLogger, cancellationToken);
        markSchema(nameof(TaskSchedulerIntentSchemaBootstrapper));
        await TaskSchedulerIntentSchemaBootstrapper.EnsureCreatedAsync(platformDb, schemaLogger, cancellationToken);
        markSchema(nameof(TaskSchedulerIntentOutcomeSchemaBootstrapper));
        await TaskSchedulerIntentOutcomeSchemaBootstrapper.EnsureCreatedAsync(platformDb, schemaLogger, cancellationToken);
        markSchema(nameof(TaskSchedulerDecisionSchemaBootstrapper));
        await TaskSchedulerDecisionSchemaBootstrapper.EnsureCreatedAsync(platformDb, schemaLogger, cancellationToken);
        markSchema(nameof(TaskSchedulerScanRunSchemaBootstrapper));
        await TaskSchedulerScanRunSchemaBootstrapper.EnsureCreatedAsync(platformDb, schemaLogger, cancellationToken);
        markSchema(nameof(ExternalAccessTokenSchemaBootstrapper));
        await ExternalAccessTokenSchemaBootstrapper.EnsureCreatedAsync(platformDb, schemaLogger, cancellationToken);
        markSchema(nameof(ExternalTaskApiSchemaBootstrapper));
        await ExternalTaskApiSchemaBootstrapper.EnsureCreatedAsync(platformDb, schemaLogger, cancellationToken);
        markSchema(nameof(ProviderFileRefSchemaBootstrapper));
        await ProviderFileRefSchemaBootstrapper.EnsureCreatedAsync(platformDb, schemaLogger, cancellationToken);
        // SKILL Hub 中央技能库（4 张 Hub* 表 + 索引）；EF 迁移快照漂移，故走同一幂等模式
        markSchema(nameof(SkillHubSchemaBootstrapper));
        await SkillHubSchemaBootstrapper.EnsureCreatedAsync(platformDb, schemaLogger, cancellationToken);
    }
}
