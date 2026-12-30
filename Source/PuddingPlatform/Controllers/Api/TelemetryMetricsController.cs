using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PuddingPlatform.Data;

namespace PuddingPlatform.Controllers.Api;

/// <summary>
/// 结构化遥测指标查询 API，用于后台统计分析和日志分析入口。
/// </summary>
[Authorize]
[ApiController]
[Route("api/diagnostics/metrics")]
public sealed class TelemetryMetricsController : ControllerBase
{
    private readonly PlatformDbContext _db;

    public TelemetryMetricsController(PlatformDbContext db)
    {
        _db = db;
    }

    /// <summary>按任务、操作或事件精确查询执行凭据。物理节点标识仅向管理员显示。</summary>
    [Authorize(Roles = "admin")]
    [HttpGet("tool-audit")]
    public async Task<ActionResult<IReadOnlyList<ToolAuditRow>>> GetToolAudit(
        [FromQuery] string workspaceId, [FromQuery] string? taskId = null,
        [FromQuery] string? opId = null, [FromQuery] string? name = null,
        [FromQuery] int limit = 100, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workspaceId) || name is not (null or "tool.execution" or "tool.egress_blocked"))
            return BadRequest("请指定工作区并选择工具执行或出站拦截事件。");

        // Filter in SQLite before applying the limit. Do not return raw errors, arguments or debug JSON.
        var rows = await _db.Database.SqlQuery<ToolAuditRow>($"""
            SELECT occurred_at_utc AS OccurredAtUtc, name, status, count_value AS Count,
                   json_extract(dimensions_json, '$.tool_name') AS Tool,
                   json_extract(dimensions_json, '$.node_id') AS NodeId,
                   nullif(json_extract(dimensions_json, '$.task_id'), '') AS TaskId,
                   json_extract(dimensions_json, '$.op_id') AS OpId,
                   CAST(nullif(json_extract(dimensions_json, '$.exit_code'), '') AS INTEGER) AS ExitCode,
                   json_extract(dimensions_json, '$.rule') AS Rule,
                   json_extract(dimensions_json, '$.target') AS Target,
                   CAST(nullif(json_extract(dimensions_json, '$.http_status'), '') AS INTEGER) AS HttpStatus,
                   CAST(json_extract(dimensions_json, '$.omitted_denials') AS INTEGER) AS OmittedDenials
            FROM telemetry_metric_events
            WHERE workspace_id = {workspaceId} AND category = 'tool'
              AND name IN ('tool.execution', 'tool.egress_blocked') AND ({name} IS NULL OR name = {name})
              AND json_valid(dimensions_json) AND json_extract(dimensions_json, '$.node_id') IS NOT NULL
              AND ({taskId} IS NULL OR json_extract(dimensions_json, '$.task_id') = {taskId})
              AND ({opId} IS NULL OR json_extract(dimensions_json, '$.op_id') = {opId})
            ORDER BY occurred_at_utc DESC, id DESC LIMIT {Math.Clamp(limit, 1, 500)}
            """).ToListAsync(ct);
        return Ok(rows);
    }

    /// <summary>
    /// GET /api/diagnostics/metrics/summary
    /// 按 category/name/status 聚合最近的遥测事实。
    /// </summary>
    [HttpGet("summary")]
    public async Task<ActionResult<TelemetryMetricsSummaryDto>> GetSummary(
        [FromQuery] string? workspaceId,
        [FromQuery] string? sessionId,
        [FromQuery] string? category,
        [FromQuery] string? name,
        [FromQuery] string? sinceUtc,
        [FromQuery] int limit = 100,
        CancellationToken ct = default)
    {
        var maxGroups = Math.Clamp(limit, 1, 500);
        var query = _db.TelemetryMetricEvents.AsNoTracking();
        if (HttpContext != null && !User.IsInRole("admin"))
        {
            var visible = Services.WorkspaceAccessQuery.FilterAccessibleWorkspaces(_db, ChatOwner.Authenticated(User) ?? "")
                .Select(w => w.WorkspaceId);
            query = query.Where(e => visible.Contains(e.WorkspaceId!));
        }

        if (!string.IsNullOrWhiteSpace(workspaceId))
            query = query.Where(e => e.WorkspaceId == workspaceId);
        if (!string.IsNullOrWhiteSpace(sessionId))
            query = query.Where(e => e.SessionId == sessionId);
        if (!string.IsNullOrWhiteSpace(category))
            query = query.Where(e => e.Category == category);
        if (!string.IsNullOrWhiteSpace(name))
            query = query.Where(e => e.Name == name);
        var rows = await query.ToListAsync(ct);
        if (!string.IsNullOrWhiteSpace(sinceUtc))
            rows = rows
                .Where(e => string.CompareOrdinal(e.OccurredAtUtc, sinceUtc) >= 0)
                .ToList();

        var groups = rows
            .GroupBy(e => new { e.Category, e.Name, e.Status })
            .Select(g => new TelemetryMetricSummaryGroupDto(
                g.Key.Category,
                g.Key.Name,
                g.Key.Status,
                g.Count(),
                g.Sum(e => e.CountValue ?? 0),
                g.Average(e => (double?)e.DurationMs),
                g.Max(e => e.DurationMs),
                g.Count(e => e.Severity == "error"),
                g.Max(e => e.OccurredAtUtc)!))
            .OrderByDescending(g => g.LastOccurredAtUtc)
            .Take(maxGroups)
            .ToList();

        return Ok(new TelemetryMetricsSummaryDto(
            TotalGroups: groups.Count,
            Groups: groups));
    }
}

public sealed record ToolAuditRow(
    string OccurredAtUtc, string Name, string Status, long Count, string Tool, string NodeId,
    string? TaskId, string OpId, int? ExitCode, string? Rule, string? Target, int? HttpStatus, int? OmittedDenials);

public sealed record TelemetryMetricsSummaryDto(
    int TotalGroups,
    IReadOnlyList<TelemetryMetricSummaryGroupDto> Groups);

public sealed record TelemetryMetricSummaryGroupDto(
    string Category,
    string Name,
    string? Status,
    int EventCount,
    long CountValueSum,
    double? AverageDurationMs,
    long? MaxDurationMs,
    int ErrorCount,
    string LastOccurredAtUtc);
