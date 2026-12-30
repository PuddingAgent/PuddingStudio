using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Abstractions;
using PuddingCode.Platform;
using PuddingPlatform.Data;

namespace PuddingPlatform.Services;

/// <summary>The most recent main-thread CLI receipt. Keep context estimates separate from billed usage.</summary>
public sealed record CliSessionUsage(string Driver, string? ModelId, string RecordedAt,
    long? InputTokens, long? OutputTokens, long? CacheReadTokens, double? CacheHitRatio,
    long? ContextUsedTokens, long? ContextWindowTokens, string? ContextSource, bool WindowEstimated)
{
    private sealed record CliUsageReceipt(string? ProviderId, string? ProfileId, string? ModelId, CliUsageCounters? Usage,
        bool AggregateOfSubAgent);
    private sealed record CliUsageCounters(long? InputTokens, long? OutputTokens, long? CacheReadTokens,
        bool InputIncludesCache, long? ContextUsedTokens, long? ContextWindowTokens, string? ContextSource);

    public static async Task<CliSessionUsage?> ReadAsync(IConversationEventQueries db, string workspaceId, string sessionId,
        Func<IReadOnlyList<LlmModelInfo>> models, CancellationToken ct)
    {
        var rows = db.ConversationEvents.AsNoTracking()
            .Where(e => e.WorkspaceId == workspaceId && e.ConversationId == sessionId &&
                e.Type == ConversationEventTypes.UsageRecorded)
            .OrderByDescending(e => e.Sequence).Take(32)
            .Select(e => new { e.Payload, e.OccurredAt }).AsAsyncEnumerable();
        await foreach (var row in rows.WithCancellation(ct))
        {
            CliUsageReceipt? frame;
            try { frame = JsonSerializer.Deserialize<CliUsageReceipt>(row.Payload, JsonSerializerOptions.Web); }
            catch (JsonException) { return null; }
            if (frame?.AggregateOfSubAgent == true) continue;
            // Never fall through to another engine's previous thread.
            if (frame is not { ProfileId: "studio.cli", ProviderId: "cli:codex" or "cli:dsh" or "cli:antigravity",
                    Usage: { } usage }) return null;

            var input = Valid(usage.InputTokens);
            var read = Valid(usage.CacheReadTokens);
            double? ratio = usage.InputIncludesCache && input is > 0 && read <= input
                ? (double)read.Value / input.Value : null;
            var window = usage.ContextWindowTokens is > 0 ? usage.ContextWindowTokens : null;
            var estimated = false;
            if (window is null && !string.IsNullOrWhiteSpace(frame.ModelId))
            {
                var limits = models().Where(m => m.ModelId == frame.ModelId && !m.IsEmbedding && m.MaxContextTokens > 0)
                    .Select(m => m.MaxContextTokens).Distinct().Take(2).ToArray();
                if (limits.Length == 1)
                {
                    window = limits[0];
                    estimated = true;
                }
            }
            var source = usage.ContextSource is "cli" or "request" or "text" ? usage.ContextSource : null;
            return new(frame.ProviderId[4..], frame.ModelId, row.OccurredAt, input, Valid(usage.OutputTokens),
                read, ratio, source is null ? null : Valid(usage.ContextUsedTokens), window, source, estimated);
        }
        return null;

        static long? Valid(long? value) => value is >= 0 ? value : null;
    }
}
