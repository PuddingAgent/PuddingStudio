using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Platform;
using PuddingMemoryEngine.Data;
using PuddingMemoryEngine.Services;
using PuddingPlatform.Data;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Eventing;

namespace PuddingPlatform.Controllers.Api;

[Authorize(Roles = "admin")]
[ApiController]
[Route("api/admin/auto-dream/{workspaceId}/{agentId}")]
public sealed class AutoDreamApiController(AutoDreamService dreams, DreamEventConsumer events,
    IDbContextFactory<MemoryDbContext> memory, IDbContextFactory<MemoryLibraryDbContext> library,
    IDbContextFactory<PlatformDbContext> platform, ISubconsciousRuntimeControl control,
    IOptions<SubconsciousOptions> options, WorkspaceAgentFileService agents) : ControllerBase
{
    private bool Paused => control.IsPaused || !options.Value.EnableWorker ||
        !options.Value.Scheduling.Enabled || options.Value.Scheduling.DryRun;

    [HttpGet("status")]
    public async Task<IActionResult> Status(string workspaceId, string agentId, CancellationToken ct)
    {
        await using var db = await memory.CreateDbContextAsync(ct);
        var jobs = db.SubconsciousJobs.AsNoTracking().Where(j => j.WorkspaceId == workspaceId &&
            j.AgentId == agentId && j.JobType == SubconsciousJobTypes.AutoDream);
        var recent = await jobs.OrderByDescending(j => j.UpdatedAt)
            .Select(j => new { j.Status, j.UpdatedAt, j.RetryCount }).FirstOrDefaultAsync(ct);
        var waiting = await jobs.CountAsync(j => j.Status == "pending" || j.Status == "retrying", ct);
        var running = await jobs.AnyAsync(j => j.Status == "processing", ct);
        await using var catalog = await library.CreateDbContextAsync(ct);
        var plans = catalog.DreamPlans.AsNoTracking().Where(p => p.WorkspaceId == workspaceId && p.AgentId == agentId);
        var changes = plans.SelectMany(p => p.Changes);
        var runs = catalog.DreamRuns.AsNoTracking().Where(r => r.WorkspaceId == workspaceId && r.AgentId == agentId);
        var runCount = await runs.CountAsync(ct);
        var latest = await runs.OrderByDescending(r => r.StartedAt).FirstOrDefaultAsync(ct);
        var applied = await changes.CountAsync(c => c.Decisions.Any(d => d.Action == "apply")
            && !c.Decisions.Any(d => d.Action == "undo"), ct);
        applied += await runs.Where(r => r.Mode == "catalog").SumAsync(r => r.Applied, ct);
        var lastAt = await plans.MaxAsync(p => (long?)p.CreatedAt, ct);
        if (latest != null && (lastAt == null || latest.UpdatedAt > lastAt)) lastAt = latest.UpdatedAt;
        var state = Paused ? "paused" : running ? "running" : waiting > 0 ? "queued"
            : recent?.Status == "dead_letter" || latest?.State == "failed" ? "failed" : "idle";
        return Ok(new { state, waiting, runCount, applied, lastAt, recent, latest });
    }

    [HttpGet("plans")]
    public async Task<IActionResult> History(string workspaceId, string agentId, [FromQuery] int offset,
        CancellationToken ct)
    {
        if (offset < 0) return BadRequest();
        return Ok(await dreams.HistoryAsync(workspaceId, agentId, offset, ct));
    }

    public sealed record RunRequest(string? SessionId);

    [HttpPost("preview")]
    public async Task<IActionResult> Preview(string workspaceId, string agentId, [FromBody] RunRequest request,
        CancellationToken ct)
    {
        if (Paused) return Conflict(new { error = "后台整理已暂停，恢复后可重新整理。" });
        if (await agents.GetAgentAsync(workspaceId, agentId, ct) == null) return NotFound();
        var job = DreamEventConsumer.MakeJob(workspaceId, agentId, "manual", "manual", "deep");
        if (!string.IsNullOrWhiteSpace(request.SessionId))
        {
            await using var db = await platform.CreateDbContextAsync(ct);
            var ids = await db.ChatMessages.AsNoTracking().Where(x => x.WorkspaceId == workspaceId &&
                x.AgentInstanceId == agentId && x.Role == "user" && x.SessionId == request.SessionId)
                .OrderByDescending(x => x.Id).Take(12).Select(x => x.Id).ToListAsync(ct);
            if (ids.Count == 0) return UnprocessableEntity(new { error = "当前会话还没有可整理的用户消息。" });
            job = DreamEventConsumer.MakeJob(workspaceId, agentId, request.SessionId, "manual", "session", ids[^1], ids[0]);
        }
        await events.SubmitAsync(job, $"manual-dream:{Guid.NewGuid():N}", null, ct);
        return Accepted(new { queued = true });
    }

    [HttpGet("runs")]
    public async Task<IActionResult> Runs(string workspaceId, string agentId, [FromQuery] int offset, CancellationToken ct)
    {
        if (offset < 0) return BadRequest();
        await using var db = await library.CreateDbContextAsync(ct);
        var runs = await db.DreamRuns.AsNoTracking().Where(r => r.WorkspaceId == workspaceId && r.AgentId == agentId)
            .OrderByDescending(r => r.StartedAt).ThenByDescending(r => r.Id).Skip(offset).Take(20)
            .Include(r => r.Steps.OrderBy(s => s.Sequence)).AsSplitQuery().ToListAsync(ct);
        await using var jobs = await memory.CreateDbContextAsync(ct);
        var queue = await jobs.SubconsciousJobs.AsNoTracking().Where(j => j.WorkspaceId == workspaceId &&
            j.AgentId == agentId && j.JobType == SubconsciousJobTypes.AutoDream)
            .OrderByDescending(j => j.UpdatedAt).ThenByDescending(j => j.JobId).Skip(offset).Take(20)
            .Select(j => new { j.JobId, j.Status, j.CreatedAt, j.StartedAt, j.CompletedAt, j.UpdatedAt, j.RetryCount,
                configuration = j.ErrorMessage != null && (j.ErrorMessage.Contains("unavailable route")
                    || j.ErrorMessage.Contains("AgentConfigurationException")) }).ToListAsync(ct);
        return Ok(new { runs, queue });
    }

    [HttpGet("plans/{planId}")]
    public async Task<IActionResult> Detail(string workspaceId, string agentId, string planId, CancellationToken ct)
    {
        await using var db = await library.CreateDbContextAsync(ct);
        var plan = await db.DreamPlans.AsNoTracking().Where(p => p.WorkspaceId == workspaceId &&
            p.AgentId == agentId && p.Id == planId).Include(p => p.Changes).ThenInclude(c => c.Decisions)
            .AsSplitQuery().SingleOrDefaultAsync(ct);
        return plan == null ? NotFound() : Ok(plan);
    }
}
