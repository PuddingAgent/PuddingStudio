using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using PuddingMemoryEngine;
using PuddingMemoryEngine.Data;

namespace PuddingPlatform.Data;

public static class MemoryDatabaseRegistration
{
    public static void AddMemoryDatabases(this IServiceCollection services, string memoryConnStr)
    {
        services.AddDbContextFactory<MemoryDbContext>(opt =>
        {
            opt.UseSqlite(memoryConnStr).AddInterceptors(PlatformSqliteConnectionInterceptor.Memory);
            opt.ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning));
        }, ServiceLifetime.Singleton);

        services.AddDbContextFactory<MemoryLibraryDbContext>(opt =>
        {
            opt.UseSqlite(memoryConnStr).AddInterceptors(PlatformSqliteConnectionInterceptor.Memory);
            opt.ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning));
        }, ServiceLifetime.Singleton);
    }

    public static async Task EnsureInitializedAsync(IServiceProvider services)
    {
        var coreMemoryFactory = services.GetRequiredService<
            IDbContextFactory<MemoryDbContext>>();
        var libraryMemoryFactory = services.GetRequiredService<
            IDbContextFactory<MemoryLibraryDbContext>>();
        var memoryLogger = services
            .GetRequiredService<ILoggerFactory>()
            .CreateLogger("MemoryDatabaseInitialization");

        await MemoryDbInitializer.InitializeAsync(coreMemoryFactory);
        await MemoryLibraryDbInitializer.InitializeAsync(libraryMemoryFactory, memoryLogger);
    }
}
