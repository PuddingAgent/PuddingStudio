using System.Globalization;
using PuddingCode.Models;

namespace PuddingCode.Platform;

/// <summary>Measured cost of a completed child run delivered to its parent. Never a billing input.</summary>
public sealed record ReturnedStageCost(long ElapsedMs, long? Tokens)
{
    private const string DurationKey = "child_elapsed_ms", TokensKey = "child_total_tokens";

    public static void AddTo(Dictionary<string, string> metadata, long elapsedMs, TokenUsageDto? usage)
    {
        metadata[DurationKey] = elapsedMs.ToString(CultureInfo.InvariantCulture);
        var tokens = usage?.GetReportedTotal();
        if (tokens.HasValue) metadata[TokensKey] = tokens.Value.ToString(CultureInfo.InvariantCulture);
    }

    public static ReturnedStageCost? FromDelivery(IReadOnlyDictionary<string, string>? metadata)
    {
        if (metadata == null || metadata.GetValueOrDefault(MessageFabricTurnMetadata.IsIngress) != "true" ||
            metadata.GetValueOrDefault("intent") != "subagent_result" ||
            metadata.GetValueOrDefault(MessageFabricTurnMetadata.FromKind) != "agent" ||
            metadata.GetValueOrDefault(MessageFabricTurnMetadata.FromId) is not { Length: > 0 } sender ||
            metadata.GetValueOrDefault("sub_agent_id") != sender ||
            !long.TryParse(metadata.GetValueOrDefault(DurationKey), NumberStyles.None, CultureInfo.InvariantCulture, out var elapsed) ||
            elapsed > TimeSpan.MaxValue.Ticks / TimeSpan.TicksPerMillisecond) return null;
        return new(elapsed, long.TryParse(metadata.GetValueOrDefault(TokensKey), NumberStyles.None,
            CultureInfo.InvariantCulture, out var tokens) ? tokens : null);
    }
}
