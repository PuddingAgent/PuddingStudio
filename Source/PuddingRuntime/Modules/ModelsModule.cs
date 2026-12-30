using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Runtime;
using PuddingCode.Security;
using PuddingRuntime.Services;

namespace PuddingRuntime;

public static class ModelsModule
{
    public static IServiceCollection AddImageGenerationProvider(this IServiceCollection services)
    {
        services.AddSingleton<IImageGenerationProvider, VolcengineArkImageGenerationProvider>();
        return services;
    }

    public static IServiceCollection AddProviderRateLimiter(this IServiceCollection services)
    {
        services.AddSingleton<ProviderRateLimiter>();
        return services;
    }

    public static IServiceCollection AddDirectModels(this IServiceCollection services)
    {
        services.AddSingleton<IRuntimeLlmClient, DirectLlmClient>();
        services.AddSingleton<IEmbeddingService, OpenAiEmbeddingService>();
        return services;
    }

    public static IServiceCollection AddJevModule(this IServiceCollection services, bool useProductUserAgent)
    {
        // ── Jev 决策模型（POST {baseUrl}/api/v1/decide，返回结构化决策数据）────
        // 连接参数（端点/密钥/模型）由 JevDecisionOptionsProvider 从配置 Jev 节 +
        // JEV_* 环境变量 + 可选 KeyVault 解析；密钥只在内存使用，不落日志。
        services.AddHttpClient(JevDecisionService.HttpClientName, client =>
        {
            if (useProductUserAgent)
                client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", PuddingUserAgent.Value);
            client.Timeout = TimeSpan.FromSeconds(60);
        });
        services.AddSingleton<IJevDecisionOptionsProvider, JevDecisionOptionsProvider>();
        services.AddSingleton<IJevDecisionService, JevDecisionService>();
        return services;
    }

    public static IServiceCollection AddLlmInvocation(this IServiceCollection services)
    {
        // 潜意识/记忆链路只表达“要做哪类 LLM 语义任务”，不再自己实现 provider
        // 解析、密钥注入、协议调用和用量记录。这样后续把子代理、记忆整理或特定
        // Agent 调用封装成工具时，都会经过同一条 LLM 基础设施边界。
        services.AddSingleton<ILlmProfileResolver, PuddingRuntime.Services.LlmProfileResolver>();
        services.AddSingleton<ILlmInvocationService, LlmInvocationService>();
        services.AddSingleton<IMemoryLlmClient, MemoryLlmInvocationClient>();
        return services;
    }

    public static IServiceCollection AddOutboundTransport(
        this IServiceCollection services,
        IConfiguration configuration,
        Func<IServiceProvider,
        OutboundPolicyRuntime> createPolicy)
    {
        var directLlmTransportOptions = configuration
            .GetSection(DirectLlmTransportOptions.SectionName)
            .Get<DirectLlmTransportOptions>() ?? new DirectLlmTransportOptions();

        services.AddSingleton(directLlmTransportOptions);
        services.AddSingleton<OutboundPolicyRuntime>(createPolicy);
        foreach (var scope in new[] { ModelNetworkScope.Public, ModelNetworkScope.Private, ModelNetworkScope.Local })
        {
            services.AddHttpClient(scope.ClientName, client =>
            {
                client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", PuddingUserAgent.Value);
                client.Timeout = TimeSpan.FromHours(2);
            }).ConfigurePrimaryHttpMessageHandler(sp => scope.Policy(sp.GetRequiredService<OutboundPolicyRuntime>())
                .CreateHandler(directLlmTransportOptions.CreatePrimaryHandler()));
        }

        services.AddHttpClient("HttpFetchSkill", client =>
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", PuddingUserAgent.Value);
            client.Timeout = TimeSpan.FromSeconds(30);
        });

        services.AddHttpClient("WebhookOutbound")
            .ConfigurePrimaryHttpMessageHandler(() => OutboundUrlSafetyPolicy.Public.CreateHandler());

        services.AddHttpClient("SkillPackageDL", client =>
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", PuddingUserAgent.Value);
            client.Timeout = TimeSpan.FromMinutes(2);
        }).ConfigurePrimaryHttpMessageHandler(() => OutboundUrlSafetyPolicy.SkillDownload.CreateHandler());

        // ── TTS/ASR 语音 Provider ──
        services.AddHttpClient("DashScopeTts", client =>
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", PuddingUserAgent.Value);
            client.Timeout = TimeSpan.FromSeconds(30);
        });
        services.AddHttpClient("DashScopeAsr", client =>
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", PuddingUserAgent.Value);
            client.Timeout = TimeSpan.FromSeconds(60);
        });
        services.AddHttpClient("VoiceAudioDownload", client =>
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", PuddingUserAgent.Value);
            client.Timeout = TimeSpan.FromSeconds(30);
        });
        return services;
    }

    public static IServiceCollection AddVoiceProviders(this IServiceCollection services)
    {
        services.AddSingleton<PuddingCode.Abstractions.IVoiceProviderFactory, PuddingRuntime.Services.VoiceProviderFactory>();
        return services;
    }

    public static IServiceCollection AddAudioTranscoder(this IServiceCollection services)
    {
        services.AddSingleton<PuddingCode.Abstractions.IAudioTranscoder, PuddingRuntime.Services.ManagedOggOpusTranscoder>();
        return services;
    }
}
