using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace PuddingController.Data;

public static class ControllerDatabaseRegistration
{
    public static IServiceCollection AddControllerDatabase(this IServiceCollection services, string connectionString)
    {
        return services.AddDbContextFactory<ControllerDbContext>(options =>
        {
            options.UseSqlite(connectionString);
            options.ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning));
        }, ServiceLifetime.Singleton);
    }

    public static Task EnsureCreatedAsync(IServiceProvider scopedServices, CancellationToken cancellationToken) =>
        scopedServices.GetRequiredService<ControllerDbContext>().Database.EnsureCreatedAsync(cancellationToken);
}
