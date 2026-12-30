using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.EntityFrameworkCore;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Scheduling;
using PuddingScheduling;

namespace PuddingPlatform.Controllers.Api;

public sealed record WorkspaceScheduleDto(
    Guid ScheduleId, string WorkspaceId, string Name, string? Description, string CronExpression, string TimeZoneId,
    string Handler, JsonElement Payload, string CatchUpPolicy, string ConcurrencyPolicy, bool IsEnabled,
    DateTimeOffset? NextRunAtUtc, DateTimeOffset? LastRunAtUtc, DateTimeOffset? LastFireTimeUtc, string? LastRunStatus,
    string? LastTaskId, string? LastWorkflowRunId, string? LastError, long Revision, string? CreatedBy,
    string? UpdatedBy, DateTimeOffset? CreatedAtUtc, DateTimeOffset? UpdatedAtUtc);

public sealed record WorkspaceScheduleRunDto(
    Guid RunId, Guid ScheduleId, DateTimeOffset ScheduledFireTimeUtc, DateTimeOffset StartedAtUtc,
    string TriggerMode, string Status, string? TaskId, string? WorkflowRunId, string? Error);

public sealed record WorkspaceScheduleRequest(
    string? Name, string? Description, string? CronExpression, string? TimeZoneId,
    string? Handler, JsonElement Payload, string? CatchUpPolicy, string? ConcurrencyPolicy, bool? IsEnabled,
    long? ExpectedRevision, string? WorkspaceId);

public sealed record ScheduleToggle(bool? IsEnabled, long? ExpectedRevision);
public sealed record ScheduleTrigger(bool IgnoreConcurrency = false);
public sealed record SchedulePreviewRequest(string? CronExpression, string? TimeZoneId, int? Count);
public sealed record SchedulePreview(bool Valid, string? ErrorCode, string? ErrorMessage, string? NormalizedCron,
    string TimeZoneId, int? MinIntervalMinutes, IReadOnlyList<DateTimeOffset> NextOccurrencesUtc);

[ApiController]
[Authorize]
[Route("api/workspaces/{workspaceId}/schedules")]
public sealed class WorkspaceSchedulesController(
    PlatformDbContext db, WorkspaceScheduleService schedules, TimeProvider clock) : ControllerBase
{
    private const int EnabledLimit = 50;
    private AuthorizedWorkspace? Grant => HttpContext.Features.Get<AuthorizedWorkspace>();
    private bool Permitted(string workspace, WorkspaceAccessPolicy minimum) =>
        Grant is { } grant && grant.WorkspaceId == workspace && grant.Level >= minimum;

    private static string Status(ScheduleRunStatus status) => status switch
    {
        ScheduleRunStatus.Dispatched => "dispatched",
        ScheduleRunStatus.SkippedConcurrent => "skipped_concurrent",
        ScheduleRunStatus.SkippedWorkspaceUnavailable => "skipped_workspace_unavailable",
        _ => "failed"
    };

    private static WorkspaceScheduleDto ToDto((AutomationScheduleRecord Schedule, ScheduleDispatch? Latest) item)
    {
        var (row, last) = item;
        return new(row.Id, row.WorkspaceId, row.Name, row.Description, row.CronExpression, row.TimeZoneId,
            row.Handler, JsonSerializer.Deserialize<JsonElement>(row.PayloadJson ?? "{}"),
            row.CatchUp == CatchUpPolicy.RunOnce ? "run_once" : "skip",
            row.Concurrency == ConcurrencyPolicy.Allow ? "allow" : "forbid", row.IsEnabled,
            row.NextRunAtUtc, row.LastRunAtUtc, row.LastFireTimeUtc, last == null ? null : Status(last.Status),
            last?.TaskId, last?.WorkflowRunId, last?.Error, row.Revision,
            row.CreatedBy, row.UpdatedBy, row.CreatedAtUtc, row.UpdatedAtUtc);
    }

    private static WorkspaceScheduleRunDto ToRun(ScheduleRun run) => new(
        run.RunId, run.ScheduleId, run.ScheduledFireTimeUtc, run.StartedAtUtc,
        run.TriggerMode == ScheduleTriggerMode.Manual ? "manual" : "scheduled",
        Status(run.Result.Status), run.Result.TaskId, run.Result.WorkflowRunId, run.Result.Error);

    private IActionResult InvalidTarget() => BadRequest(new
        { code = "schedule.invalid_target", message = "请检查计划名称、执行策略和当前工作区内的执行目标。" });

    private IActionResult VersionConflict() => Conflict(new
        { code = "schedule.version_conflict", message = "计划已有更新，请刷新后重试。" });

    private IActionResult Missing() => NotFound(new
        { code = "schedule.invalid_target", message = "计划不存在或已删除，请刷新列表。" });

    [HttpPost("preview")]
    [RequireWorkspaceAccess(WorkspaceAccessPolicy.ReadOnly)]
    public IActionResult Preview(string workspaceId, [FromBody] SchedulePreviewRequest request) =>
        Permitted(workspaceId, WorkspaceAccessPolicy.ReadOnly)
            ? Ok(Compute(request, clock.GetUtcNow())) : WorkspaceRouteAuthorizationFilter.Denied(workspaceId);

    private static SchedulePreview Compute(SchedulePreviewRequest request, DateTimeOffset now)
    {
        var zoneId = request.TimeZoneId?.Trim() ?? "Asia/Shanghai";
        if (zoneId.Length == 0 || !TimeZoneInfo.TryFindSystemTimeZoneById(zoneId, out var zone))
            return new(false, "schedule.invalid_timezone", "请选择有效时区。", null, zoneId, null, []);
        SchedulePreview invalid = new(false, "schedule.invalid_cron", "请输入有效的五段定时表达式。", null, zone.Id, null, []);
        CronExpression cron;
        try { cron = CronExpression.Parse(request.CronExpression ?? ""); }
        catch (ArgumentException) { return invalid; }
        var next = new List<DateTimeOffset>();
        var cursor = now;
        var count = Math.Clamp(request.Count ?? 3, 1, 10);
        var minimum = cron.MinimumIntervalMinutes(zone, now);
        for (var i = 0; i < Math.Max(2, count); i++)
        {
            if (cron.NextOccurrence(zone, cursor) is not { } occurrence) return invalid;
            if (i > 0) minimum = Math.Min(minimum, (int)(occurrence - cursor).TotalMinutes);
            if (i < count) next.Add(occurrence);
            cursor = occurrence;
        }
        return minimum < 5
            ? new(false, "schedule.interval_too_short", "两次执行至少间隔 5 分钟。", cron.Source, zone.Id, minimum, [])
            : new(true, null, null, cron.Source, zone.Id, minimum, next);
    }

    [HttpGet]
    public async Task<IActionResult> List(string workspaceId, CancellationToken ct)
    {
        if (!Permitted(workspaceId, WorkspaceAccessPolicy.ReadOnly)) return WorkspaceRouteAuthorizationFilter.Denied(workspaceId);
        var store = await schedules.OpenAsync(db, ct);
        return Ok(new { items = (await store.ListAsync(workspaceId, null, ct)).Select(ToDto) });
    }

    private async Task<IActionResult> WithSchedule(string workspace, Guid id, CancellationToken ct,
        Func<SqliteScheduleStore, AutomationScheduleRecord, ScheduleDispatch?, Task<IActionResult>> action)
    {
        var read = HttpMethods.IsGet(Request.Method);
        if (!Permitted(workspace, read ? WorkspaceAccessPolicy.ReadOnly : WorkspaceAccessPolicy.Write))
            return WorkspaceRouteAuthorizationFilter.Denied(workspace);
        var store = await schedules.OpenAsync(db, ct);
        var (row, last) = (await store.ListAsync(workspace, id, ct)).SingleOrDefault();
        if (row == null)
            return await store.OwnerAsync(id, ct) == null ? Missing() : WorkspaceRouteAuthorizationFilter.Denied(workspace);
        if (!read && row.Handler == HouseInspectionSchedule.Handler) return InvalidTarget();
        return await action(store, row, last);
    }

    [HttpGet("{scheduleId:guid}")]
    public Task<IActionResult> Get(string workspaceId, Guid scheduleId, CancellationToken ct) =>
        WithSchedule(workspaceId, scheduleId, ct, (_, row, last) => Task.FromResult<IActionResult>(Ok(ToDto((row, last)))));

    [HttpGet("{scheduleId:guid}/runs")]
    public Task<IActionResult> Runs(string workspaceId, Guid scheduleId, CancellationToken ct,
        [FromQuery] int limit = 20, [FromQuery] int offset = 0) =>
        WithSchedule(workspaceId, scheduleId, ct, async (store, _, _) =>
        {
            var (items, total) = await store.RunsAsync(workspaceId, scheduleId, Math.Clamp(limit, 1, 200), ct, Math.Max(0, offset));
            return Ok(new { items = items.Select(ToRun), total });
        });

    [HttpPost]
    public async Task<IActionResult> Create(string workspaceId, [FromBody] WorkspaceScheduleRequest body, CancellationToken ct)
    {
        if (!Permitted(workspaceId, WorkspaceAccessPolicy.Write)) return WorkspaceRouteAuthorizationFilter.Denied(workspaceId);
        return await DefineAsync(await schedules.OpenAsync(db, ct), workspaceId, null, body, ct);
    }

    [HttpPut("{scheduleId:guid}")]
    public Task<IActionResult> Update(string workspaceId, Guid scheduleId, [FromBody] WorkspaceScheduleRequest body, CancellationToken ct) =>
        WithSchedule(workspaceId, scheduleId, ct, (store, row, _) => DefineAsync(store, workspaceId, row, body, ct));

    private async Task<IActionResult> DefineAsync(SqliteScheduleStore store, string workspace,
        AutomationScheduleRecord? previous, WorkspaceScheduleRequest body, CancellationToken ct)
    {
        if (previous != null && body.ExpectedRevision == null)
            return BadRequest(new { code = "schedule.version_conflict", message = "缺少计划版本，请刷新后重试。" });
        if (previous != null && body.ExpectedRevision != previous.Revision) return VersionConflict();
        if (string.IsNullOrWhiteSpace(body.Name) || body.Payload.ValueKind != JsonValueKind.Object ||
            body.Handler is not (WorkspaceScheduleService.TaskHandler or WorkspaceScheduleService.WorkflowHandler) ||
            body.CatchUpPolicy is not (null or "skip" or "run_once") ||
            body.ConcurrencyPolicy is not (null or "forbid" or "allow")) return InvalidTarget();
        var now = clock.GetUtcNow();
        var timing = Compute(new(body.CronExpression, body.TimeZoneId, 1), now);
        if (!timing.Valid) return BadRequest(new { code = timing.ErrorCode, message = timing.ErrorMessage });
        var enabled = body.IsEnabled ?? previous?.IsEnabled ?? true;
        var row = new AutomationScheduleRecord(previous?.Id ?? Guid.NewGuid(), body.Name.Trim(),
            timing.NormalizedCron!, timing.TimeZoneId, body.Handler, body.Payload.GetRawText(),
            body.CatchUpPolicy == "run_once" ? CatchUpPolicy.RunOnce : CatchUpPolicy.Skip, enabled,
            enabled ? timing.NextOccurrencesUtc[0] : null, previous?.LastRunAtUtc, previous?.LastFireTimeUtc,
            previous?.Revision ?? 1, workspace, body.Description,
            body.ConcurrencyPolicy == "allow" ? ConcurrencyPolicy.Allow : ConcurrencyPolicy.Forbid,
            previous?.CreatedBy ?? Grant!.Actor, Grant!.Actor, previous?.CreatedAtUtc ?? now, now);
        if (!await schedules.ValidTargetAsync(row, db.Database.GetDbConnection(), ct)) return InvalidTarget();
        return await SaveAsync(store, row, previous == null, ct);
    }

    private async Task<IActionResult> SaveAsync(SqliteScheduleStore store, AutomationScheduleRecord row, bool create, CancellationToken ct)
    {
        var result = await store.SaveAsync(row, create, EnabledLimit, ct);
        if (result == ScheduleSaveResult.Conflict) return VersionConflict();
        if (result == ScheduleSaveResult.QuotaExceeded)
            return BadRequest(new { code = "schedule.quota_exceeded", message = "工作区最多启用 50 条计划，请先停用其他计划。" });
        var saved = (await store.ListAsync(row.WorkspaceId, row.Id, ct)).SingleOrDefault();
        return saved.Schedule == null ? Missing() : Ok(ToDto(saved));
    }

    [HttpPost("{scheduleId:guid}/toggle")]
    public Task<IActionResult> Toggle(string workspaceId, Guid scheduleId, [FromBody] ScheduleToggle body, CancellationToken ct) =>
        WithSchedule(workspaceId, scheduleId, ct, async (store, row, last) =>
        {
            if (body.ExpectedRevision is { } revision && revision != row.Revision) return VersionConflict();
            if (body.IsEnabled is not { } enabled) return InvalidTarget();
            if (row.IsEnabled == enabled) return Ok(ToDto((row, last)));
            var now = clock.GetUtcNow();
            DateTimeOffset? next = null;
            if (enabled)
            {
                var timing = Compute(new(row.CronExpression, row.TimeZoneId, 1), now);
                if (!timing.Valid) return BadRequest(new { code = timing.ErrorCode, message = timing.ErrorMessage });
                if (!await schedules.ValidTargetAsync(row, db.Database.GetDbConnection(), ct)) return InvalidTarget();
                next = timing.NextOccurrencesUtc[0];
            }
            return await SaveAsync(store, row with { IsEnabled = enabled, NextRunAtUtc = next,
                UpdatedAtUtc = now, UpdatedBy = Grant!.Actor }, false, ct);
        });

    [HttpPost("{scheduleId:guid}/trigger-now")]
    public Task<IActionResult> Trigger(string workspaceId, Guid scheduleId, CancellationToken ct,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] ScheduleTrigger? body = null) =>
        WithSchedule(workspaceId, scheduleId, ct, async (store, row, _) =>
        {
            var run = await store.TriggerAsync(row, clock.GetUtcNow(), body?.IgnoreConcurrency == true, ct);
            if (run == null) return VersionConflict();
            if (run.Result.TaskId != null) schedules.NotifyCommitted();
            return Ok(ToRun(run));
        });

    [HttpDelete("{scheduleId:guid}")]
    public Task<IActionResult> Delete(string workspaceId, Guid scheduleId, CancellationToken ct) =>
        WithSchedule(workspaceId, scheduleId, ct, async (store, _, _) =>
            await store.DeleteAsync(workspaceId, scheduleId, ct) ? NoContent() : Missing());
}
