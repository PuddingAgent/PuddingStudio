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
    }
}
