using Microsoft.Extensions.DependencyInjection.Extensions;
using Pudding.Api.Contracts;
using PuddingCode.Goals;
using PuddingEventing.Contracts;
using PuddingExecutionResources.Contracts;
using PuddingPlatform.Services.Eventing;
using PuddingPlatform.Services.ExecutionBudgets;
using PuddingPlatform.Services.Goals;
using PuddingPlatform.Services.Plugins;
using PuddingPlatform.Services.Reviews;
using PuddingReviews.Contracts;

namespace PuddingPlatform;

public static class GoalEngineModule
{
    public static IServiceCollection AddGoalStores(this IServiceCollection services)
    {
        // ── Goal 持久控制面（ADR-074 G1/G2：持久 Goal + durable 单轮续行）──
        services.AddSingleton<GoalOutboxSignal>();
        services.AddSingleton<GoalOutboxStore>();
        services.AddSingleton<GoalSettlementStore>();
        // ── PA-01 跨轮持久预算账本（S5：唯一产品账本；不再注册内存实现为产品根）──
        services.AddSingleton<ExecutionBudgetStore>();
        services.AddSingleton<IExecutionBudgetLedger>(sp => sp.GetRequiredService<ExecutionBudgetStore>());
        services.AddSingleton<IExecutionBudgetRecoveryLedger>(sp => sp.GetRequiredService<ExecutionBudgetStore>());
        services.AddSingleton<ExecutionBudgetReconciler>();
        services.AddSingleton<ExecutionBudgetApiAdapter>();
        services.AddSingleton<IExecutionBudgetApi>(sp => sp.GetRequiredService<ExecutionBudgetApiAdapter>());
        // ── PA-03 持久验收任务（S5：Job 持久状态；结论仅为评审建议）──
        services.AddSingleton<ReviewJobStore>();
        services.AddSingleton<IReviewJobStore>(sp => sp.GetRequiredService<ReviewJobStore>());
        services.AddSingleton<IReviewJobByGoalReader>(sp => sp.GetRequiredService<ReviewJobStore>());
        services.AddSingleton<ReviewEventOutbox>();
        services.AddSingleton<IReviewEventOutbox>(sp => sp.GetRequiredService<ReviewEventOutbox>());
        services.AddSingleton<GoalReviewObjectiveSource>();
        services.AddSingleton<IReviewObjectiveSource>(sp => sp.GetRequiredService<GoalReviewObjectiveSource>());
        services.AddSingleton<ReviewEvidenceReader>();
        services.AddSingleton<IReviewEvidenceReader>(sp => sp.GetRequiredService<ReviewEvidenceReader>());
        services.AddSingleton<ConversationReviewCompletionSink>();
        services.AddSingleton<IReviewCompletionSink>(sp => sp.GetRequiredService<ConversationReviewCompletionSink>());
        services.AddSingleton<ReviewEventDispatcher>();
        services.AddSingleton<ReviewCompletionProjection>();
        // ── PA-07A S5 插件后台任务协议（持久受理 + 幂等提交）──
        services.AddSingleton<PluginJobStore>();
        services.AddSingleton<IPluginJobStore>(sp => sp.GetRequiredService<PluginJobStore>());
        // ── PA-07A S5 订阅 grant/checkpoint（Ack 与游标推进同事务）──
        services.AddSingleton<SubscriptionStore>();
        services.AddSingleton<ISubscriptionStore>(sp => sp.GetRequiredService<SubscriptionStore>());
        services.AddSingleton<IEventCheckpointStore>(sp => sp.GetRequiredService<SubscriptionStore>());
        services.AddSingleton<EventDeliveryStore>();
        services.AddSingleton<IEventDeliveryStore>(sp => sp.GetRequiredService<EventDeliveryStore>());
        return services;
    }

    public static IServiceCollection AddGoalEngineModule(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<ReviewBudgetSequencer>();
        services.AddSingleton<ReviewGoalConversationResolver>();
        services.AddSingleton<IReviewGoalConversationResolver>(sp => sp.GetRequiredService<ReviewGoalConversationResolver>());
        services.AddSingleton<ExecutionReviewQueryService>();
        services.AddHostedService<ReviewOutboxDispatcherWorker>();
        services.AddSingleton<IGoalReviewRequirementPolicy, NoGoalReviewRequirementPolicy>();
        services.AddSingleton<IGoalReviewCompletionGate, GoalReviewCompletionGate>();
        services.AddSingleton<IGoalIterationVerifier, ConservativeGoalIterationVerifier>();
        services.AddSingleton<GoalAcceptanceContractStore>();
        services.AddSingleton<GoalContractRefinementStore>();
        services.AddSingleton<GoalCheckRecordStore>();
        services.AddSingleton<GoalAcceptanceContractPlanner>();
        services.AddSingleton<IGoalCheckRunner, GoalCheckRunner>();
        services.AddScoped<GoalRunStore>();
        services.AddScoped<IGoalCommandService, GoalCommandService>();
        services.AddScoped<IGoalQueryService, GoalQueryService>();
        services.AddScoped<GoalRestartReconciler>();
        services.Configure<GoalRunOptions>(
            configuration.GetSection(GoalRunOptions.SectionName));
        services.AddHostedService<GoalContinuationWorker>();
        services.AddHostedService<GoalSettlementWorker>();
        services.TryAddSingleton(TimeProvider.System);
        return services;
    }
}
