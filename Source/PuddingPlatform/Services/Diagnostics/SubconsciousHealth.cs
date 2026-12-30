using Microsoft.EntityFrameworkCore;

namespace PuddingPlatform.Services.Diagnostics;

public static class SubconsciousHealth
{
    public static void MapSubconsciousHealth(this WebApplication app)
    {
        app.MapGet("/health/subconscious", async (
            IDbContextFactory<PuddingMemoryEngine.Data.MemoryDbContext> dbFactory,
            ILoggerFactory loggerFactory,
            CancellationToken ct) =>
        {
            var logger = loggerFactory.CreateLogger("HealthCheck");
            try
            {
                await using var db = await dbFactory.CreateDbContextAsync(ct);

                var recentJobs = await db.SubconsciousJobLogs
                    .AsNoTracking()
                    .OrderByDescending(j => j.CreatedAt)
                    .Take(10)
                    .Select(j => new
                    {
                        j.JobId,
                        j.SessionId,
                        j.Status,
                        j.FactsExtracted,
                        j.FactsMerged,
                        j.FactsDiscarded,
                        j.ElapsedMs,
                        j.LlmModelId,
                        j.ErrorMessage,
                        j.CreatedAt
                    })
                    .ToListAsync(ct);

                var totalFacts = await db.MemoryFacts.CountAsync(f => f.Status == "active", ct);
                var totalPrefs = await db.MemoryPreferences.CountAsync(ct);

                return Results.Ok(new
                {
                    recentJobs,
                    summary = new
                    {
                        totalJobs = recentJobs.Count,
                        successCount = recentJobs.Count(j => j.Status == "completed"),
                        failCount = recentJobs.Count(j => j.Status == "failed"),
                        totalFacts,
                        totalPreferences = totalPrefs
                    },
                    timestamp = DateTimeOffset.UtcNow
                });
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "[HealthCheck] Subconscious status query failed");
                return Results.Ok(new { status = "unavailable", error = "服务状态暂不可用。" });
            }
        }).RequireAuthorization(policy => policy.RequireRole("admin"));
    }
}
