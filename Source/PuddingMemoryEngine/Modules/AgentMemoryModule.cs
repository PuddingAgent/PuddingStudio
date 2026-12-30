using Microsoft.Extensions.DependencyInjection;
using PuddingCode.Abstractions;
using PuddingMemoryEngine.Data;
using PuddingMemoryEngine.Services;
using PuddingRuntime.Services;

namespace PuddingMemoryEngine;

public static class AgentMemoryModule
{
    public static IServiceCollection AddAgentMemoryModule(this IServiceCollection services)
    {
        services.AddSingleton<SessionMemoryStore>();
        services.AddSingleton<WorkspaceMemoryStore>();
        services.AddSingleton<MemoryBoundaryService>();
        services.AddSingleton<MemoryEngine>();
        services.AddSingleton<IMemoryEngine>(sp => sp.GetRequiredService<MemoryEngine>());
        services.AddSingleton<IMemoryIndexer, TagTreeIndexer>();
        services.AddSingleton<IMemoryLibrary, MemoryLibrary>();
        services.AddSingleton<IMemoryLibraryConvenience>(sp =>
            new MemoryLibraryConvenience(
                sp.GetRequiredService<IMemoryLibrary>(),
                sp.GetService<IMemoryLlmClient>(),
                sp.GetService<ILLMConfigResolver>()));
        return services;
    }

    public static IServiceCollection AddImportantMemory(this IServiceCollection services)
    {
        services.AddSingleton<IImportantMemoryService, LibraryImportantMemoryService>();
        return services;
    }

    public static IServiceCollection AddFactMemory(this IServiceCollection services)
    {
        services.AddSingleton<IMemoryLibrarian, MemoryLibrarian>();
        services.AddSingleton<FactMemoryService>();
        // 事实记忆落库出口：默认 Null（零副作用），只有显式开启才真正写 MemoryFacts。
        // 背景（2026-11-01）：FactMemoryService 生产调用点为 0，MemoryFacts 恒 0 行。
        // 开关打开后，save_memory 在文件写入成功后同时落一条结构化事实。
        if (string.Equals(Environment.GetEnvironmentVariable("PUDDING_MEMORY_FACTS_WRITE"), "1", StringComparison.Ordinal))
            services.AddSingleton<IFactMemorySink>(sp => new FactMemorySink(sp.GetRequiredService<FactMemoryService>()));
        else
            services.AddSingleton<IFactMemorySink>(NullFactMemorySink.Instance);
        return services;
    }

    public static IServiceCollection AddMemoryRecall(this IServiceCollection services)
    {
        services.AddSingleton<MemoryRecallService>();
        services.AddSingleton<IMemoryRecallService>(sp => sp.GetRequiredService<MemoryRecallService>());
        return services;
    }

    public static IServiceCollection AddChunkIndexing(this IServiceCollection services)
    {
        services.AddSingleton<ISessionChunkIndexer, SessionChunkIndexer>();
        return services;
    }

    public static IServiceCollection AddAutoDream(this IServiceCollection services)
    {
        services.AddSingleton<AutoDreamService>();
        return services;
    }

    public static IServiceCollection AddMemoryOrchestration(this IServiceCollection services)
    {
        services.AddSingleton<ISubconsciousOrchestrator, SubconsciousOrchestrator>();
        return services;
    }

    public static IServiceCollection AddMemoryJobQueue(this IServiceCollection services)
    {
        services.AddSingleton<ISubconsciousJobQueue, SubconsciousJobQueue>();
        return services;
    }
}
