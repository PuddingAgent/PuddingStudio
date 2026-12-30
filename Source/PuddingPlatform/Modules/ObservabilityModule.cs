using Microsoft.Extensions.DependencyInjection.Extensions;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Diagnostics;
using PuddingCode.Observability;
using PuddingCode.Runtime;
using PuddingPlatform.Services;
using PuddingPlatform.Services.AgentChat;
using PuddingPlatform.Services.Diagnostics;

namespace PuddingPlatform;

public static class ObservabilityModule
{
    private sealed class ObservationLifetime(ObservationBatchWriter writer) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => writer.StopAsync(cancellationToken);
    }

    private static void AddObservationWriter(IServiceCollection services)
    {
        services.TryAddSingleton<ObservationBatchWriter>();
        services.AddHostedService<ObservationLifetime>();
    }

    public static IServiceCollection AddRuntimeActivity(this IServiceCollection services)
    {
        AddObservationWriter(services);
        services.AddSingleton<RuntimeActivitySink>();
        services.AddSingleton<IRuntimeActivitySink>(sp => sp.GetRequiredService<RuntimeActivitySink>());
        return services;
    }

    public static IServiceCollection AddObservabilityModule(this IServiceCollection services, string aspnetcoreEnvironment)
    {
        AddObservationWriter(services);
        services.AddSingleton<TelemetryMetricSink>();
        services.AddSingleton<ITelemetryMetricSink>(sp => sp.GetRequiredService<TelemetryMetricSink>());
        services.AddSingleton<IDiagnosticRedactor, DiagnosticRedactor>();
        services.AddSingleton<IConversationDiagnosticEventProjector, ConversationDiagnosticEventProjector>();
        services.AddSingleton<IExecutionLifecycleRecorder, RuntimeActivityExecutionLifecycleRecorder>();
        services.AddSingleton(new SessionTimelineRecorderOptions
        {
            Enabled = IsDiagnosticsTimelineEnabled(aspnetcoreEnvironment),
        });
        services.AddSingleton<SessionTimelineRecorder>();
        services.AddSingleton<ISessionTimelineRecorder>(sp => sp.GetRequiredService<SessionTimelineRecorder>());
        services.AddSingleton<ISessionOutputWriter, SessionOutputWriter>();
        services.AddScoped<RuntimeTimelineQueryService>();
        services.AddScoped<SessionBenchmarkDiagnosticsService>();
        services.AddScoped<IAgentRunProjectionService, AgentRunProjectionService>();
        services.AddScoped<IAgentConversationProjectionService, AgentConversationProjectionService>();
        services.AddSingleton<VisionArtifactStorageService>();
        services.AddSingleton<IVisualArtifactReferenceResolver>(sp => sp.GetRequiredService<VisionArtifactStorageService>());
        services.AddSingleton<IVisualArtifactLocalFileResolver>(sp => sp.GetRequiredService<VisionArtifactStorageService>());
        // ADR-077：image_reader 按需取图（URL/绝对路径/artifact 引用 → Workspace Artifact）。
        services.AddHttpClient("image_reader", client =>
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", PuddingUserAgent.Value);
            client.Timeout = TimeSpan.FromSeconds(60);
        });
        return services;
    }

    private static bool IsDiagnosticsTimelineEnabled(string aspnetcoreEnvironment)
    {
        var value = Environment.GetEnvironmentVariable("PUDDING_DIAGNOSTICS_TIMELINE");
        if (!string.IsNullOrWhiteSpace(value))
        {
            return value.Equals("1", StringComparison.OrdinalIgnoreCase)
                || value.Equals("true", StringComparison.OrdinalIgnoreCase)
                || value.Equals("yes", StringComparison.OrdinalIgnoreCase)
                || value.Equals("on", StringComparison.OrdinalIgnoreCase);
        }

        return aspnetcoreEnvironment.Equals("Development", StringComparison.OrdinalIgnoreCase);
    }

    public static IServiceCollection AddUsageModule(this IServiceCollection services)
    {
        // ── ADR-043：Token 使用统计闭环 ────────────────────────────────
        services.AddSingleton<TokenUsageNormalizer>();
        services.AddSingleton<TokenUsageRecorder>();
        services.AddSingleton<ITokenUsageRecorder>(sp => sp.GetRequiredService<TokenUsageRecorder>());
        services.AddSingleton<LlmGatewayUsageRecorder>();
        services.AddSingleton<ILlmGatewayUsageRecorder>(sp => sp.GetRequiredService<LlmGatewayUsageRecorder>());
        services.AddSingleton<TokenUsageDailyAggregateService>();
        services.AddSingleton<ContextLayerDailyRollupService>();
        services.AddSingleton<TokenUsageRebuildService>();
        services.AddSingleton<SessionSteeringService>();
        services.AddSingleton<ISessionSteeringService>(sp => sp.GetRequiredService<SessionSteeringService>());
        services.AddScoped<CacheDiagnosticsService>();
        services.AddScoped<ICacheDiagnosticsService>(sp => sp.GetRequiredService<CacheDiagnosticsService>());
        services.AddScoped<GoodputAttributionService>();
        services.AddScoped<IGoodputAttributionService>(sp => sp.GetRequiredService<GoodputAttributionService>());
        return services;
    }
}
