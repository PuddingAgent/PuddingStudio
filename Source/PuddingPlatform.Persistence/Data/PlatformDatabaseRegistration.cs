using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace PuddingPlatform.Data;

public static class PlatformDatabaseRegistration
{
    public static void AddPlatformDatabase(this IServiceCollection services, string connStr, bool sqlStatementMetricsEnabled)
    {
        services.AddSingleton<DbContextOptions<PlatformDbContext>>(sp =>
        {
            var opt = new DbContextOptionsBuilder<PlatformDbContext>();
            opt.UseSqlite(connStr);
            opt.AddInterceptors(sp.GetRequiredService<PlatformSqliteConnectionInterceptor>());
            if (sqlStatementMetricsEnabled)
                opt.AddInterceptors(sp.GetRequiredService<PuddingPlatform.Data.Diagnostics.SqlStatementMetricsInterceptor>());
            opt.ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning));
            return opt.Options;
        });
        services.AddSingleton<IDbContextFactory<PlatformDbContext>, PlatformDbContextFactory>();
        services.AddScoped(sp =>
            sp.GetRequiredService<IDbContextFactory<PlatformDbContext>>().CreateDbContext());
        services.AddPlatformQueries();
    }

    /// <summary>Also used by isolated hosts that supply their own scoped PlatformDbContext.</summary>
    public static void AddPlatformQueries(this IServiceCollection services)
    {
        services.AddScoped<IWorkspaceQueries>(sp => sp.GetRequiredService<PlatformDbContext>());
        services.AddScoped<IWorkspaceAccessQueries>(sp => sp.GetRequiredService<PlatformDbContext>());
        services.AddScoped<ITaskAssignmentQueries>(sp => sp.GetRequiredService<PlatformDbContext>());
        services.AddScoped<IGoalQueries>(sp => sp.GetRequiredService<PlatformDbContext>());
        services.AddScoped<IConversationHistoryQueries>(sp => sp.GetRequiredService<PlatformDbContext>());
        services.AddScoped<ISessionHistoryQueries>(sp => sp.GetRequiredService<PlatformDbContext>());
        services.AddScoped<IRunActivityQueries>(sp => sp.GetRequiredService<PlatformDbContext>());
        services.AddScoped<IConversationActivityQueries>(sp => sp.GetRequiredService<PlatformDbContext>());
        services.AddScoped<IChannelQueueQueries>(sp => sp.GetRequiredService<PlatformDbContext>());
        services.AddScoped<IMessageQueueQueries>(sp => sp.GetRequiredService<PlatformDbContext>());
        services.AddScoped<IExternalAgentChatQueries>(sp => sp.GetRequiredService<PlatformDbContext>());
        services.AddScoped<IEventDiagnosticsQueries>(sp => sp.GetRequiredService<PlatformDbContext>());
        services.AddScoped<IUsageQueries>(sp => sp.GetRequiredService<PlatformDbContext>());
        services.AddScoped<ISkillPackageQueries>(sp => sp.GetRequiredService<PlatformDbContext>());
    }
}
