using System.Security.Claims;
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
        var pending = await changes.CountAsync(c => !c.Decisions.Any(), ct);
        var applied = await changes.CountAsync(c => c.Decisions.Any(d => d.Action == "apply")
            && !c.Decisions.Any(d => d.Action == "undo"), ct);
        var lastAt = await plans.MaxAsync(p => (long?)p.CreatedAt, ct);
        var state = Paused ? "paused" : running ? "running" : waiting > 0 ? "queued"
            : recent?.Status == "dead_letter" ? "failed" : pending > 0 ? "review" : "idle";
        return Ok(new { state, waiting, pending, applied, lastAt, recent });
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
        if (Paused) return Conflict(new { error = "后台整理已暂停，恢复后可重新生成建议。" });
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

    public sealed record DecisionRequest(string Action);

    [HttpPost("plans/{planId}/changes/{changeId}")]
    public async Task<IActionResult> Decide(string workspaceId, string agentId, string planId, string changeId,
        [FromBody] DecisionRequest request, CancellationToken ct)
    {
        var actor = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(actor)) return Forbid();
        var result = await dreams.DecideAsync(workspaceId, agentId, planId, changeId, request.Action, actor, ct);
        return result switch
        {
            "missing" => NotFound(),
            "invalid" => BadRequest(),
            "conflict" => Conflict(new { error = "记忆或处理状态已发生变化，已保留最新内容。请重新查看。" }),
            "protected" => Conflict(new { error = "这条记忆受保护。请保留原文或忽略建议。" }),
            _ => Ok(new { result })
        };
    }
}
