using PuddingCode.Abstractions;
using PuddingCode.Runtime;
using PuddingExecutionResources.Contracts;
using PuddingModels;
using PuddingModels.Contracts;
using PuddingPlatform.Services.AgentWork;
using PuddingPlatform.Services.Configuration;
using PuddingPlatform.Services.ExecutionBudgets;
using PuddingPlatform.Services.Models;
using PuddingPlatform.Services.Reviews;
using PuddingReviews;
using PuddingReviews.Contracts;

namespace PuddingPlatform;

public static class ReviewModule
{
    public static IServiceCollection AddModelBudgets(this IServiceCollection services)
    {
        services.AddSingleton<IModelCatalogSource, LlmConfigModelCatalogSource>();
        services.AddSingleton<ModelCatalogAdapter>();
        services.AddSingleton<ModelCatalogApiFactory>();
        services.AddSingleton<IModelQuoteSource>(sp => new CatalogModelQuoteSource(
            sp.GetRequiredService<IModelCatalogSource>()));
        services.AddSingleton(sp => new ModelAttemptBudgetGate(
            sp.GetRequiredService<ExecutionBudgetStore>(), sp.GetRequiredService<IModelQuoteSource>()));
        // ── PA-01 P2：Runtime 的模型 attempt 预算端口 + PA-06C 动态租约代际 ──
        services.AddSingleton<IModelAttemptBudgetPort>(sp =>
            new PlatformModelAttemptBudgetPort(sp.GetRequiredService<ModelAttemptBudgetGate>()));
        services.AddSingleton<ModelLeaseRegistry>();
        return services;
    }

    public static IServiceCollection AddReviewModule(this IServiceCollection services)
    {
        services.AddSingleton<IReviewModelProvider>(sp => new PlatformReviewModelProvider(
            sp.GetRequiredService<IRuntimeLlmChatClient>(), sp.GetRequiredService<ILlmModelCatalogView>()));
        services.AddSingleton<IReviewModelLeaseSource, ReviewModelLeaseSource>();
        services.AddSingleton<IReviewEvaluationBinder>(sp => new ReviewEvaluationBinder(
            sp.GetRequiredService<ReviewModelRouter>(), sp.GetRequiredService<IReviewModelLeaseSource>(),
            sp.GetRequiredService<ModelAttemptBudgetGate>()));
        services.AddSingleton<IReviewExecutor, ReviewExecutor>();
        services.AddSingleton<ReviewJobCoordinator>();
        services.AddSingleton<ReviewAttemptReconciler>();
        services.AddSingleton(sp => new ReviewJobWorker(
            sp.GetRequiredService<ReviewJobStore>(), sp.GetRequiredService<ReviewJobCoordinator>(),
            reconciler: sp.GetRequiredService<ReviewAttemptReconciler>()));
        return services;
    }

    public static IServiceCollection AddManagedWorkBudget(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection("Pudding:ExecutionBudgets:ManagedWork");
        var options = new ManagedWorkBudgetOptions
        {
            Enabled = section.GetValue<bool>("Enabled"),
            Mode = section.GetValue<string>("Mode") ?? "Enforced",
            CostUnit = section.GetValue<string>("CostUnit") ?? "",
            MaxOutputTokens = section.GetValue<long?>("MaxOutputTokens"),
            MaxCost = section.GetValue<decimal?>("MaxCost"),
            MaxCalls = section.GetValue<int?>("MaxCalls"),
            MaxConcurrentAttempts = section.GetValue<int?>("MaxConcurrentAttempts") ?? 2,
            MaxInputTokensPerRequest = section.GetValue<long?>("MaxInputTokensPerRequest"),
        };
        services.AddSingleton<IManagedWorkBudgetPolicyProvider>(
            new ConfigurationManagedWorkBudgetPolicyProvider(options));
        // Product composition must provide the account mapper as well; the resolver resolves it for every Coordinator
        // construction (even while the policy is disabled), so a missing registration breaks ordinary chat too.
        services.AddSingleton<ExecutionBudgetAccountMapper>();
        services.AddScoped<IManagedWorkBudgetBindingResolver, ManagedWorkBudgetBindingResolver>();
        // CORE-I1-06: managed sends take a real per-model concurrency slot from the host lease generation.
        services.AddSingleton<IModelAttemptConcurrencyPort>(sp => new ModelLeaseConcurrencyPort(
            sp.GetRequiredService<ModelLeaseRegistry>(),
            sp.GetRequiredService<ILlmConfigService>()));
        return services;
    }
}
