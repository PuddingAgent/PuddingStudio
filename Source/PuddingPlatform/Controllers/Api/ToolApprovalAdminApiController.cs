using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PuddingCode.Tools;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;

namespace PuddingPlatform.Controllers.Api;

/// <summary>Admin APIs for automatic approval allowlist rules and audit records.</summary>
[Authorize]
[ApiController]
[Route("api/tool-approval")]
public sealed class ToolApprovalAdminApiController(
    IToolApprovalAllowlistStore allowlistStore,
    IToolApprovalAuditStore auditStore,
    PlatformDbContext db) : ControllerBase
{
    private async Task<bool> CanManageAsync(string? workspaceId, CancellationToken ct)
    {
        if (ChatOwner.Authenticated(User) is not { } actor) return false;
        if (User.IsInRole("admin")) return true;
        return !string.IsNullOrWhiteSpace(workspaceId) &&
            await WorkspaceAccessQuery.GetEffectiveAccessAsync(db, workspaceId, actor, ct) == WorkspaceAccessPolicy.Manage;
    }

    [HttpGet("allowlist")]
    public async Task<IActionResult> ListAllowlist(
        [FromQuery] string? workspaceId = null,
        [FromQuery] string? toolId = null,
        [FromQuery] string? status = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workspaceId) && HttpContext != null && !User.IsInRole("admin"))
            return WorkspaceRouteAuthorizationFilter.Denied("");
        var rules = await allowlistStore.ListAsync(ct);
        var filtered = rules.Where(rule =>
            (string.IsNullOrWhiteSpace(workspaceId)
             || string.Equals(rule.WorkspaceId ?? "", workspaceId, StringComparison.Ordinal))
            && (string.IsNullOrWhiteSpace(toolId)
                || string.Equals(rule.ToolId, ToolAuthorizationDefaults.NormalizeToolId(toolId), StringComparison.Ordinal))
            && (string.IsNullOrWhiteSpace(status)
                || string.Equals(rule.Status.ToString(), status, StringComparison.OrdinalIgnoreCase)));

        return Ok(new
        {
            items = filtered.Select(MapRule).ToArray(),
        });
    }

    [HttpPost("allowlist")]
    public async Task<IActionResult> CreateAllowlistRule(
        [FromBody] AllowlistRuleMutationDto request,
        CancellationToken ct)
    {
        if (!await CanManageAsync(request.WorkspaceId, ct))
            return WorkspaceRouteAuthorizationFilter.Denied("");
        if (string.IsNullOrWhiteSpace(request.ToolId))
            return BadRequest(new { message = "toolId is required." });
        if (string.IsNullOrWhiteSpace(request.Command) && string.IsNullOrWhiteSpace(request.ArgumentsJson))
            return BadRequest(new { message = "command or argumentsJson is required." });
        if (!TryParseSource(request.Source, out var source))
            return BadRequest(new { message = "source must be one of: built_in, audit_agent, human, classifier." });
        if (!TryParseStatus(request.Status, out var status))
            return BadRequest(new { message = "status must be one of: enabled, disabled." });

        var now = DateTimeOffset.UtcNow;
        var rule = new ToolApprovalAllowlistRule
        {
            RuleId = "tal_" + Guid.NewGuid().ToString("N"),
            WorkspaceId = string.IsNullOrWhiteSpace(request.WorkspaceId) ? null : request.WorkspaceId.Trim(),
            ToolId = ToolAuthorizationDefaults.NormalizeToolId(request.ToolId),
            Command = string.IsNullOrWhiteSpace(request.Command) ? null : request.Command.Trim(),
            ArgumentsJson = string.IsNullOrWhiteSpace(request.ArgumentsJson) ? null : request.ArgumentsJson.Trim(),
            Source = source,
            Status = status,
            ApprovedByAgentInstanceId = request.ApprovedByAgentInstanceId,
            ApprovedByUserId = request.ApprovedByUserId,
            ApprovalTicketId = request.ApprovalTicketId,
            Reason = request.Reason,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
        };
        await allowlistStore.SaveAsync(rule, ct);
        await SaveAuditAsync(ToolApprovalAuditEventType.AllowlistRuleCreated, rule, "Allowlist rule created from admin API.", now, ct);

        return CreatedAtAction(nameof(GetAllowlistRule), new { ruleId = rule.RuleId }, MapRule(rule));
    }

    [HttpGet("allowlist/{ruleId}")]
    public async Task<IActionResult> GetAllowlistRule(string ruleId, CancellationToken ct)
    {
        var rule = await allowlistStore.GetAsync(ruleId, ct);
        if (rule is null) return NotFound();
        if (!await CanManageAsync(rule.WorkspaceId, ct))
            return WorkspaceRouteAuthorizationFilter.Denied("");
        return Ok(MapRule(rule));
    }

    [HttpPut("allowlist/{ruleId}")]
    public async Task<IActionResult> UpdateAllowlistRule(
        string ruleId,
        [FromBody] AllowlistRuleMutationDto request,
        CancellationToken ct)
    {
        var existing = await allowlistStore.GetAsync(ruleId, ct);
        if (existing is null)
            return NotFound();
        // 先检查存量规则归属，变更范围还须有目标范围的管理权限。
        if (!await CanManageAsync(existing.WorkspaceId, ct) ||
            (request.WorkspaceId != existing.WorkspaceId && !await CanManageAsync(request.WorkspaceId, ct)))
            return WorkspaceRouteAuthorizationFilter.Denied("");
        if (string.IsNullOrWhiteSpace(request.ToolId))
            return BadRequest(new { message = "toolId is required." });
        if (string.IsNullOrWhiteSpace(request.Command) && string.IsNullOrWhiteSpace(request.ArgumentsJson))
            return BadRequest(new { message = "command or argumentsJson is required." });
        if (!TryParseSource(request.Source, out var source))
            return BadRequest(new { message = "source must be one of: built_in, audit_agent, human, classifier." });
        if (!TryParseStatus(request.Status, out var status))
            return BadRequest(new { message = "status must be one of: enabled, disabled." });

        var now = DateTimeOffset.UtcNow;
        var rule = existing with
        {
            WorkspaceId = string.IsNullOrWhiteSpace(request.WorkspaceId) ? null : request.WorkspaceId.Trim(),
            ToolId = ToolAuthorizationDefaults.NormalizeToolId(request.ToolId),
            Command = string.IsNullOrWhiteSpace(request.Command) ? null : request.Command.Trim(),
            ArgumentsJson = string.IsNullOrWhiteSpace(request.ArgumentsJson) ? null : request.ArgumentsJson.Trim(),
            Source = source,
            Status = status,
            ApprovedByAgentInstanceId = request.ApprovedByAgentInstanceId,
            ApprovedByUserId = request.ApprovedByUserId,
            ApprovalTicketId = request.ApprovalTicketId,
            Reason = request.Reason,
            UpdatedAtUtc = now,
            DisabledAtUtc = status == ToolApprovalAllowlistRuleStatus.Disabled
                ? existing.DisabledAtUtc ?? now
                : null,
        };
        await allowlistStore.SaveAsync(rule, ct);
        await SaveAuditAsync(ToolApprovalAuditEventType.AllowlistRuleUpdated, rule, "Allowlist rule updated from admin API.", now, ct);

        return Ok(MapRule(rule));
    }

    [HttpDelete("allowlist/{ruleId}")]
    public async Task<IActionResult> DisableAllowlistRule(string ruleId, CancellationToken ct)
    {
        var existing = await allowlistStore.GetAsync(ruleId, ct);
        if (existing is null)
            return NotFound();
        if (!await CanManageAsync(existing.WorkspaceId, ct))
            return WorkspaceRouteAuthorizationFilter.Denied("");

        var now = DateTimeOffset.UtcNow;
        var rule = existing with
        {
            Status = ToolApprovalAllowlistRuleStatus.Disabled,
            UpdatedAtUtc = now,
            DisabledAtUtc = now,
        };
        await allowlistStore.SaveAsync(rule, ct);
        await SaveAuditAsync(ToolApprovalAuditEventType.AllowlistRuleDisabled, rule, "Allowlist rule disabled from admin API.", now, ct);

        return NoContent();
    }

    [HttpGet("audit-events")]
    public async Task<IActionResult> ListAuditEvents(
        [FromQuery] string? workspaceId = null,
        [FromQuery] string? toolId = null,
        [FromQuery] string? eventType = null,
        [FromQuery] int limit = 200,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workspaceId) && HttpContext != null && !User.IsInRole("admin"))
            return WorkspaceRouteAuthorizationFilter.Denied("");
        limit = Math.Clamp(limit, 1, 500);
        var events = await auditStore.ListAsync(ct);
        var filtered = events.Where(evt =>
            (string.IsNullOrWhiteSpace(workspaceId)
             || string.Equals(evt.WorkspaceId ?? "", workspaceId, StringComparison.Ordinal))
            && (string.IsNullOrWhiteSpace(toolId)
                || string.Equals(evt.ToolId ?? "", ToolAuthorizationDefaults.NormalizeToolId(toolId), StringComparison.Ordinal))
            && (string.IsNullOrWhiteSpace(eventType)
                || string.Equals(FormatEventType(evt.EventType), eventType, StringComparison.OrdinalIgnoreCase)));

        return Ok(new
        {
            items = filtered.Take(limit).Select(MapAuditEvent).ToArray(),
        });
    }

    [Authorize(Roles = "admin")]
    [HttpGet("stats")]
    public async Task<IActionResult> GetStats(CancellationToken ct)
    {
        var events = await auditStore.ListAsync(ct);
        var rules = await allowlistStore.ListAsync(ct);

        return Ok(new
        {
            ticketSubmittedCount = events.LongCount(e => e.EventType == ToolApprovalAuditEventType.TicketSubmitted),
            ticketApprovedCount = events.LongCount(e => e.EventType == ToolApprovalAuditEventType.TicketApproved),
            ticketDeniedCount = events.LongCount(e => e.EventType == ToolApprovalAuditEventType.TicketDenied),
            ticketNeedHumanCount = events.LongCount(e => e.EventType == ToolApprovalAuditEventType.TicketNeedHuman),
            ticketMatchedCount = events.LongCount(e => e.EventType == ToolApprovalAuditEventType.TicketMatched),
            ticketConsumedCount = events.LongCount(e => e.EventType == ToolApprovalAuditEventType.TicketConsumed),
            ticketMismatchCount = events.LongCount(e => e.EventType == ToolApprovalAuditEventType.TicketMismatch),
            implicitApprovedCount = events.LongCount(e => e.EventType == ToolApprovalAuditEventType.ImplicitApproved),
            implicitDeniedCount = events.LongCount(e => e.EventType == ToolApprovalAuditEventType.ImplicitDenied),
            allowlistHitCount = events.LongCount(e => e.EventType == ToolApprovalAuditEventType.AllowlistHit),
            allowlistRuleCount = rules.LongCount(),
            enabledAllowlistRuleCount = rules.LongCount(r => r.Status == ToolApprovalAllowlistRuleStatus.Enabled),
            builtInAllowlistRuleCount = rules.LongCount(r => r.Source == ToolApprovalAllowlistRuleSource.BuiltIn),
            dynamicAllowlistRuleCount = rules.LongCount(r => r.Source != ToolApprovalAllowlistRuleSource.BuiltIn),
        });
    }

    private async Task SaveAuditAsync(
        ToolApprovalAuditEventType eventType,
        ToolApprovalAllowlistRule rule,
        string reason,
        DateTimeOffset now,
        CancellationToken ct)
    {
        await auditStore.SaveAsync(new ToolApprovalAuditEvent
        {
            EventId = "taa_" + Guid.NewGuid().ToString("N"),
            EventType = eventType,
            WorkspaceId = rule.WorkspaceId,
            ToolId = rule.ToolId,
            Command = rule.Command,
            ArgumentsJson = rule.ArgumentsJson,
            AllowlistRuleId = rule.RuleId,
            Source = rule.Source,
            Reason = reason,
            CreatedAtUtc = now,
        }, ct);
    }

    private static object MapRule(ToolApprovalAllowlistRule rule)
        => new
        {
            rule.RuleId,
            rule.WorkspaceId,
            rule.ToolId,
            rule.Command,
            rule.ArgumentsJson,
            source = FormatSource(rule.Source),
            status = FormatStatus(rule.Status),
            rule.ApprovedByAgentInstanceId,
            rule.ApprovedByUserId,
            rule.ApprovalTicketId,
            rule.Reason,
            rule.CreatedAtUtc,
            rule.UpdatedAtUtc,
            rule.DisabledAtUtc,
            rule.HitCount,
            rule.LastHitAtUtc,
        };

    private static object MapAuditEvent(ToolApprovalAuditEvent evt)
        => new
        {
            evt.EventId,
            eventType = FormatEventType(evt.EventType),
            evt.WorkspaceId,
            evt.SessionId,
            evt.AgentInstanceId,
            evt.UserId,
            evt.ToolId,
            evt.Command,
            evt.ArgumentsJson,
            evt.OriginalCommand,
            evt.OriginalArgumentsJson,
            evt.TicketId,
            evt.AllowlistRuleId,
            evt.AllowlistRuleCommand,
            evt.AllowlistRuleArgumentsJson,
            evt.AllowlistRuleHitCount,
            decision = evt.Decision?.ToString().ToLowerInvariant(),
            source = evt.Source.HasValue ? FormatSource(evt.Source.Value) : null,
            evt.ReviewerModel,
            evt.Reason,
            evt.CreatedAtUtc,
        };

    private static bool TryParseSource(string? value, out ToolApprovalAllowlistRuleSource source)
    {
        source = ToolApprovalAllowlistRuleSource.Human;
        return (value ?? "human").Trim().Replace("-", "_", StringComparison.Ordinal).ToLowerInvariant() switch
        {
            "built_in" or "builtin" => Set(ToolApprovalAllowlistRuleSource.BuiltIn, out source),
            "audit_agent" or "auditagent" => Set(ToolApprovalAllowlistRuleSource.AuditAgent, out source),
            "human" => Set(ToolApprovalAllowlistRuleSource.Human, out source),
            // 分类器落的规则必须在管理端可创建/可修改：漏掉这一支会让前端编辑分类器规则时收到 400。
            "classifier" => Set(ToolApprovalAllowlistRuleSource.Classifier, out source),
            _ => false,
        };
    }

    private static bool TryParseStatus(string? value, out ToolApprovalAllowlistRuleStatus status)
    {
        status = ToolApprovalAllowlistRuleStatus.Enabled;
        return (value ?? "enabled").Trim().Replace("-", "_", StringComparison.Ordinal).ToLowerInvariant() switch
        {
            "enabled" => Set(ToolApprovalAllowlistRuleStatus.Enabled, out status),
            "disabled" => Set(ToolApprovalAllowlistRuleStatus.Disabled, out status),
            _ => false,
        };
    }

    private static bool Set<T>(T value, out T target)
    {
        target = value;
        return true;
    }

    private static string FormatSource(ToolApprovalAllowlistRuleSource source)
        => source switch
        {
            ToolApprovalAllowlistRuleSource.BuiltIn => "built_in",
            ToolApprovalAllowlistRuleSource.AuditAgent => "audit_agent",
            ToolApprovalAllowlistRuleSource.Human => "human",
            // Classifier 必须显式映射：曾因落到 `_ => "human"` 而导致分类器落的规则
            // 被当作 human 上报（审计溯源字段报错），且前端无法区分来源。
            ToolApprovalAllowlistRuleSource.Classifier => "classifier",
            // 兜底不再默认 human：未来新增来源时宁可如实回显枚举名，也不要把来源说错。
            _ => source.ToString().ToLowerInvariant(),
        };

    private static string FormatStatus(ToolApprovalAllowlistRuleStatus status)
        => status == ToolApprovalAllowlistRuleStatus.Disabled ? "disabled" : "enabled";

    private static string FormatEventType(ToolApprovalAuditEventType eventType)
        // 单一来源：事件名 wire 映射在 ToolApprovalWire（本控制器原本自带一份只有 13 条分支的私有映射，
        // 导致其余事件落到丢下划线的兜底名，并使 eventType 过滤对它们失效——2026-09-21 修正）。
        => ToolApprovalWire.ToWire(eventType);

    public sealed record AllowlistRuleMutationDto
    {
        public string? WorkspaceId { get; init; }
        public required string ToolId { get; init; }
        public string? Command { get; init; }
        public string? ArgumentsJson { get; init; }
        public string? Source { get; init; }
        public string? Status { get; init; }
        public string? ApprovedByAgentInstanceId { get; init; }
        public string? ApprovedByUserId { get; init; }
        public string? ApprovalTicketId { get; init; }
        public string? Reason { get; init; }
    }
}
