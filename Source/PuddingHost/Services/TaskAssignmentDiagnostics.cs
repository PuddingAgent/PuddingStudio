using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PuddingAgentHub.Contracts;
using PuddingAgentRuntimeBridge;
using PuddingCode.Diagnostics;
using PuddingCode.Platform;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Services.Tasks;

namespace PuddingHost.Services;

/// <summary>Read-only projection of runtime_activity, including DirectLlmClient transport failures.</summary>
internal static class TaskAssignmentDiagnostics
{
    // Hard limit on the entire UTF-8 tool result, including JSON escaping, separators and truncation flag.
    private const int MaxResultBytes = 16 * 1024;
    private sealed record DiagnosticsRequest(DateTimeOffset? FromUtc = null, DateTimeOffset? ToUtc = null,
        string? Component = null, string? ErrorCode = null, string? TraceId = null, int Limit = 50);
    private sealed record DiagnosticEntry(string StartedAtUtc, string Component, string TraceId, string ErrorCode,
        string Text, long? DurationMs);

    internal static async Task<JsonElement> InvokeAsync(BridgeTurn turn, IHubTurnEndpoint endpoint,
        StudioCliPeerMailbox mailbox, IServiceScopeFactory scopes, ExecutionLease lease, JsonElement args, CancellationToken ct)
    {
        if (turn.Origin is not BridgeOrigin.TaskAssignment binding)
            throw new HubException(HubError.Forbidden);
        HubScope live;
        try { live = endpoint.WhoAmI(); }
        catch (HubException ex) when (ex.Code == HubError.TurnClosed) { throw new HubException(HubError.Forbidden); }

        // Reuse the account, installation, crew lifecycle and assignment checks without fetching history.
        await mailbox.ReadAsync(true, ct, includeReplies: false);
        await using var services = scopes.CreateAsyncScope();
        var provider = services.ServiceProvider;
        if (!provider.GetRequiredService<IOptions<WorkspaceTaskFeatureOptions>>().Value.Enabled)
            throw new HubException(HubError.Forbidden);
        return await ReadAsync(provider.GetRequiredService<PlatformDbContext>(),
            provider.GetRequiredService<TaskAgentCommandService>(), live, lease, binding.AssignmentId, args, ct);
    }

    internal static async Task<JsonElement> ReadAsync(PlatformDbContext db, TaskAgentCommandService tasks,
        HubScope scope, ExecutionLease lease, string boundAssignment, JsonElement args, CancellationToken ct)
    {
        var who = scope.Principal;
        if (scope.Permissions != HubPermissions.AssignedTasks || string.IsNullOrWhiteSpace(scope.TaskId) ||
            string.IsNullOrWhiteSpace(boundAssignment) || lease.WorkspaceId != who.WorkspaceId ||
            lease.ConversationId != scope.SessionId || lease.TurnId != scope.TurnId ||
            args.EnumerateObject().Any(p => p.Name.Equals("workspaceId", StringComparison.OrdinalIgnoreCase) ||
                                            p.Name.Equals("workspace_id", StringComparison.OrdinalIgnoreCase)))
            throw new HubException(HubError.Forbidden);

        // Use the persisted, renewable lease. The original lease's deadline may have been extended.
        async Task RequireLiveAsync()
        {
            var now = DateTimeOffset.UtcNow;
            var nowMs = now.ToUnixTimeMilliseconds();
            if (scope.ExpiresAt <= now || !await db.ExecutionRuns.AnyAsync(r =>
                    r.RunId == lease.RunId && r.WorkerId == lease.WorkerId && r.FencingToken == lease.FencingToken &&
                    r.CommandId == lease.CommandId && r.ConversationId == scope.SessionId && r.TurnId == scope.TurnId &&
                    (r.Status == "running" || r.Status == "leased") && r.LeaseUntil > nowMs, ct))
                throw new HubException(HubError.Forbidden);

            if (await tasks.FindPeerAssignmentAsync(who.WorkspaceId, who.AgentId, scope.TaskId,
                    scope.SessionId, lease.RunId, ct) != boundAssignment)
                throw new HubException(HubError.Forbidden);
        }

        await RequireLiveAsync();
        var request = args.Deserialize<DiagnosticsRequest>(HubWire.Json) ?? throw new HubException(HubError.InvalidRequest);
        var end = request.ToUtc?.ToUniversalTime() ?? DateTimeOffset.UtcNow;
        if (end < DateTimeOffset.MinValue.AddHours(1)) throw new HubException(HubError.InvalidRequest);
        var start = request.FromUtc?.ToUniversalTime() ?? end.AddHours(-1);
        if (start >= end || end - start > TimeSpan.FromHours(24) || request.Limit is < 1 or > 100 ||
            !ValidFilter(request.Component, 64) || !ValidFilter(request.ErrorCode, 128) || !ValidFilter(request.TraceId, 64))
            throw new HubException(HubError.InvalidRequest);

        // RuntimeActivitySink stores UTC round-trip timestamps. Filter before LIMIT and never materialize
        // free-form summaries, exception text, session identifiers, metadata or conversation payloads.
        var from = start.ToString("O");
        var to = end.ToString("O");
        var query = db.RuntimeActivities.AsNoTracking().Where(a => a.WorkspaceId == who.WorkspaceId &&
            (a.SessionId == null || a.SessionId == scope.SessionId) && (a.UserId == null || a.UserId == who.ActorId) &&
            string.Compare(a.StartedAtUtc, from) >= 0 && string.Compare(a.StartedAtUtc, to) < 0);
        if (request.Component != null) query = query.Where(a => a.Component == request.Component);
        if (request.ErrorCode != null) query = query.Where(a => a.ErrorCode == request.ErrorCode);
        if (request.TraceId != null) query = query.Where(a => a.TraceId == request.TraceId);
        var rows = await query.OrderByDescending(a => a.StartedAtUtc).ThenByDescending(a => a.Id)
            .Take(request.Limit + 1)
            .Select(a => new { a.StartedAtUtc, a.Component, a.TraceId, a.ErrorCode, a.Status, a.DurationMs })
            .ToListAsync(ct);

        var entries = new List<DiagnosticEntry>();
        // false is one byte longer than true. Reserve it even when the next row may not fit.
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { entries, truncated = false }, HubWire.Json).Length;
        foreach (var row in rows.Take(request.Limit))
        {
            var code = Identifier("errorCode", row.ErrorCode, 128);
            var text = DiagnosticCauseCatalog.TryGet(code, out var cause) ? cause.UserMessage : row.Status switch
            {
                "started" => "运行已开始。",
                "succeeded" => "运行成功。",
                "failed" => "运行失败。",
                "cancelled" => "运行已取消。",
                "deferred" => "运行已推迟。",
                "retried" => "已重试。",
                _ => "已记录运行事件。"
            };
            var entry = new DiagnosticEntry(
                DiagnosticEvidenceRedactor.Sanitize("startedAtUtc", DateTimeOffset.Parse(row.StartedAtUtc,
                    CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal).ToUniversalTime().ToString("O")),
                Identifier("component", row.Component, 64), Identifier("traceId", row.TraceId, 64), code,
                DiagnosticEvidenceRedactor.Sanitize("text", text), row.DurationMs);
            bytes += JsonSerializer.SerializeToUtf8Bytes(entry, HubWire.Json).Length + (entries.Count == 0 ? 0 : 1);
            if (bytes > MaxResultBytes) break;
            entries.Add(entry);
        }
        // A release or reassignment while reading must also discard the result, including an empty page.
        await RequireLiveAsync();
        return JsonSerializer.SerializeToElement(new { entries, truncated = entries.Count < rows.Count }, HubWire.Json);
    }

    private static bool ValidFilter(string? value, int length) =>
        value == null || value.Length <= length && !string.IsNullOrWhiteSpace(value);

    private static string Identifier(string key, string? value, int length)
    {
        // Sanitize detects API keys, but paths and arbitrary prose must also be excluded from labels.
        var safe = DiagnosticEvidenceRedactor.Sanitize(key, value);
        return safe.Length <= length && !safe.StartsWith('.') &&
               safe.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.') &&
               !DiagnosticEvidenceRedactor.ShouldRedactKey(safe)
            ? safe : DiagnosticEvidenceRedactor.RedactedValue;
    }
}
