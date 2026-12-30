using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Models;

namespace PuddingPlatform;

public static class ModelConfigurationModule
{
    public static IServiceCollection AddModelConfigurationModule(this IServiceCollection services, PuddingDataPaths dataPaths)
    {
        // ── 统一 LLM 配置服务（data/config/llm.providers.json，唯一来源）──────────
        // 启动时加载一次，不热重载。DB 不再存储 LLM 配置（简化架构）。
        var fileConfigLoader = new PuddingFileConfigLoader(dataPaths);

        var loadResult = fileConfigLoader.LoadLlmProvidersAsync().GetAwaiter().GetResult();
        if (!loadResult.Success)
        {
            var errorSummary = string.Join("\n  - ", loadResult.Errors);
            throw new InvalidOperationException(
                $"LLM providers config validation failed:\n  - {errorSummary}");
        }

        var llmConfigService = new PuddingFileLlmConfigService(loadResult.Config!);
        services.AddSingleton(fileConfigLoader);
        services.AddSingleton(llmConfigService);
        services.AddSingleton<ILlmConfigService>(llmConfigService);

        // ── 文件式 LLM Provider/Model 管理（A方案：Controller → Service → JSON 文件）──
        services.AddSingleton<LlmProviderFileService>();
        services.AddSingleton<ISystemCliDiscovery, PuddingHost.Services.SystemCliDiscovery>();
        services.AddSingleton<CliProviderService>();
        services.AddSingleton<IUnifiedModelCatalog, UnifiedModelCatalog>();
        services.AddSingleton<GlobalModelPoolService>();
        services.AddSingleton<WorkspaceModelPoolStore>();
        services.AddSingleton<IModelPoolResolver, ModelPoolResolver>();
        services.AddSingleton<ILlmResourcePoolService>(sp => sp.GetRequiredService<LlmProviderFileService>());

        // ── 文件式 TTS/ASR 语音 Provider/Model 管理 ──
        services.AddSingleton<VoiceProviderFileService>();
        return services;
    }
}
