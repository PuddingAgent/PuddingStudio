using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Core;
using PuddingPlatform.Services;
using PuddingPlatform.Services.ExternalApi;
using PuddingPlatform.Services.Security;

namespace PuddingPlatform;

public static class MediaModule
{
    public static IServiceCollection AddExternalAccessModule(this IServiceCollection services)
    {
        // ── External Access Token（ADR-075 第三方任务看板认证）─────────
        services.AddSingleton<ExternalTaskApiOptionsProvider>();
        services.AddSingleton<ExternalAccessTokenStore>();
        services.AddSingleton<ExternalAccessTokenService>();
        services.AddSingleton(sp => new PuddingAgents.AgentAdapterRegistry(
            sp.GetRequiredService<TimeProvider>(), TimeSpan.FromSeconds(90)));
        // AddHostedService 同时注册 Singleton 实例；认证 Handler 通过
        // RequestServices.GetService 获取并投递 last-used 合并写。
        services.AddHostedService<ExternalAccessTokenUsageCoalescer>();
        return services;
    }

    public static IServiceCollection AddMediaModule(this IServiceCollection services)
    {
        // ── External Task API v1（ADR-075 P2 基本功能：评价 + 幂等 + 门控）──
        services.AddSingleton<TaskEvaluationStore>();
        services.AddSingleton<ExternalApiIdempotencyStore>();
        services.AddSingleton<PuddingPlatform.Controllers.External.V1.ExternalApiGateFilter>();

        // ── 用户头像上传落盘到 wwwroot/user-avatars/，由静态文件中间件对外提供服务。──
        services.AddSingleton<UserAvatarStorageService>();
        services.AddHttpClient(
                RemoteImageArtifactImportService.HttpClientName,
                client =>
                {
                    client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", PuddingUserAgent.Value);
                    client.Timeout = TimeSpan.FromSeconds(60);
                })
            .ConfigurePrimaryHttpMessageHandler(
                RemoteImageArtifactImportService.CreatePublicNetworkHandler);
        services.AddSingleton<RemoteImageArtifactImportService>();
        services.AddHttpClient("ImageGeneration", client =>
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", PuddingUserAgent.Value);
            client.Timeout = TimeSpan.FromMinutes(3);
        });
        return services;
    }

    public static IServiceCollection AddMediaStorage(this IServiceCollection services)
    {
        services.AddSingleton<IImageGenerationService, ImageGenerationService>();
        services.AddSingleton<AudioArtifactStorageService>();
        services.AddSingleton<IAudioArtifactReferenceResolver>(sp => sp.GetRequiredService<AudioArtifactStorageService>());
        services.AddSingleton<IAudioArtifactLocalFileResolver>(sp => sp.GetRequiredService<AudioArtifactStorageService>());
        return services;
    }

    public static IServiceCollection AddVisualReasoning(this IServiceCollection services)
    {
        services.AddSingleton<IVisualArtifactResolver, VisualArtifactResolverBridge>();
        services.AddSingleton<IAudioArtifactResolver, AudioArtifactResolverBridge>();
        services.AddScoped<SessionTitleService>();
        services.AddScoped<TokenCostService>();
        services.AddScoped<IVisualReasoningService, DefaultVisualReasoningService>();
        services.AddHttpClient("DashScopeVisualReasoning", client =>
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", PuddingUserAgent.Value);
        });

        // ── LLM Provider 余额查询（多服务商计费适配器注册表）──
        // DeepSeek 适配器：GET {baseUrl}/user/balance；新服务商实现 ILlmBalanceProvider 后在此注册。
        services.AddSingleton<ILlmBalanceProvider, DeepSeekLlmBalanceProvider>();
        return services;
    }

    public static IServiceCollection AddVoiceServices(this IServiceCollection services)
    {
        services.AddSingleton<PuddingCode.Abstractions.IVoiceSynthesisService, PuddingPlatform.Services.VoiceSynthesisService>();
        services.AddSingleton<PuddingCode.Abstractions.IAudioTranscriptionService, PuddingPlatform.Services.AudioTranscriptionService>();
        services.AddSingleton<PuddingPlatform.Services.RealtimeAudioTranscriptionService>();
        services.AddSingleton<PuddingPlatform.Services.VoiceStreamTicketStore>();
        return services;
    }
}
