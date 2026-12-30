using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PuddingCode.Abstractions;
using PuddingCode.Runtime;
using PuddingMemoryEngine.Data;
using PuddingMemoryEngine.Services;
using PuddingRuntime.Services;

namespace PuddingMemoryEngine;

public static class MemoryStorageExtensions
{
    public static IServiceCollection AddConversationMemory(this IServiceCollection services)
    {
        services.TryAddSingleton<IConversationMemoryFactory, ConversationMemoryFactory>();
        services.TryAddSingleton<IMemoryIndexSource, MemoryIndexSource>();
        services.TryAddSingleton<IDreamRevision>(sp => sp.GetRequiredService<AutoDreamService>());
        services.TryAddSingleton<ICompositionStore>(sp =>
            new SqliteCompositionStore(sp.GetRequiredService<IDbContextFactory<MemoryDbContext>>()));
        return services;
    }

    /// <summary>Memory services for stand-alone Runtime composition. Product Host owns its own registrations.</summary>
    public static IServiceCollection AddPuddingMemoryStorage(this IServiceCollection services)
    {
        services.AddSingleton<SessionMemoryStore>();
        services.AddSingleton<WorkspaceMemoryStore>();
        services.AddSingleton<MemoryBoundaryService>();
        services.AddSingleton<MemoryEngine>();
        services.AddSingleton<IMemoryEngine>(sp => sp.GetRequiredService<MemoryEngine>());
        services.AddSingleton<IMemoryIndexer, TagTreeIndexer>();
        services.TryAddSingleton<SkillEvolutionDeduplicationService>();
        services.AddSingleton<AutoDreamService>();
        services.AddSingleton<ISubconsciousOrchestrator, SubconsciousOrchestrator>();
        services.TryAddSingleton<ISubconsciousJobQueue, SubconsciousJobQueue>();
        return services.AddConversationMemory();
    }
}
