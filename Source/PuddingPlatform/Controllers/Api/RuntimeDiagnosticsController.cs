using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PuddingCode.Observability;

namespace PuddingPlatform.Controllers.Api;

[Authorize]
[ApiController]
[Route("api/runtime")]
public sealed class RuntimeDiagnosticsController : ControllerBase
{
    private readonly IRuntimeActivitySink _activitySink;
    private readonly IHostMetricsService _hostMetrics;
    private readonly ILogger<RuntimeDiagnosticsController> _logger;

    public RuntimeDiagnosticsController(
        IRuntimeActivitySink activitySink,
        IHostMetricsService hostMetrics,
        ILogger<RuntimeDiagnosticsController> logger)
    {
        _activitySink = activitySink;
        _hostMetrics = hostMetrics;
        _logger = logger;
    }

    [HttpGet("activities")]
    public async Task<ActionResult<IReadOnlyList<RuntimeActivity>>> GetActivities(
        [FromQuery] string? traceId,
        [FromQuery] string? sessionId,
        [FromQuery] string? executionId,
        [FromQuery] string? component,
        [FromQuery] int limit = 100,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId) && HttpContext != null && !User.IsInRole("admin"))
            return WorkspaceRouteAuthorizationFilter.Denied("");
        var query = new RuntimeActivityQuery
        {
            TraceId = traceId,
            SessionId = sessionId,
            ExecutionId = executionId,
            Component = component,
            Limit = Math.Clamp(limit, 1, 500),
        };

        var activities = await _activitySink.QueryAsync(query, ct);

        _logger.LogDebug(
            "[RuntimeDiagnostics] GET activities trace={TraceId} session={SessionId} execution={ExecutionId} component={Component} count={Count}",
            traceId,
            sessionId,
            executionId,
            component,
            activities.Count);

        return Ok(activities);
    }

    /// <summary>
    /// GET /api/runtime/host-metrics
    /// 采集本机环境性能指标（CPU / 内存 / 磁盘 / Top N 进程），供诊断页与运维核查使用。
    /// 仅管理员可访问；底层任意维度不可用时优雅降级返回 200 + available=false，不抛 500。
    /// </summary>
    [Authorize(Roles = "admin")]
    [HttpGet("host-metrics")]
    public async Task<ActionResult<HostMetricsSnapshot>> GetHostMetrics(
        [FromQuery] int topN = HostMetricsQuery.DefaultTopN,
        [FromQuery] string? sortBy = "memory",
        CancellationToken ct = default)
    {
        if (HttpContext != null && !User.IsInRole("admin"))
            return WorkspaceRouteAuthorizationFilter.Denied("");

        var query = new HostMetricsQuery
        {
            TopN = Math.Clamp(topN, 1, HostMetricsQuery.MaxTopN),
            SortBy = HostMetricsCalculator.NormalizeSortBy(sortBy),
        };

        var snapshot = await _hostMetrics.CollectAsync(query, ct);

        _logger.LogDebug(
            "[RuntimeDiagnostics] GET host-metrics topN={TopN} sortBy={SortBy} cpuAvailable={CpuAvailable} memAvailable={MemAvailable} drives={Drives} procs={Procs}",
            query.TopN,
            query.SortBy,
            snapshot.Cpu.Available,
            snapshot.Memory.Available,
            snapshot.Disks.Drives.Count,
            snapshot.Processes.SampledProcessCount);

        return Ok(snapshot);
    }
}
