using Microsoft.EntityFrameworkCore;
using PuddingPlatform.Data;

namespace PuddingPlatform.Services.Mobile;

public sealed class MobileQrLoginCleanup(IServiceScopeFactory scopes, ILogger<MobileQrLoginCleanup> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
                await PruneAsync(db, DateTimeOffset.UtcNow, stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Unable to prune expired mobile QR logins");
            }
        }
    }

    // Drain old backlogs in bounded writes. Creation is limited to 40 per 10 seconds.
    internal static Task<int> PruneAsync(PlatformDbContext db, DateTimeOffset now, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync($"""
            DELETE FROM mobile_qr_logins WHERE rowid IN (
                SELECT rowid FROM mobile_qr_logins WHERE expires_at_utc<{now.AddHours(-1)}
                ORDER BY expires_at_utc LIMIT 512
            )
            """, ct);
}
