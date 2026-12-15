using System.Text.Json;

namespace PuddingHarnessAudit;

/// <summary>Versioned, content-free wire format. Rounds are one-based provider attempts.</summary>
public sealed record HarnessTurn
{
    public required int SchemaVersion { get; init; }
    public required DateTimeOffset CompletedAt { get; init; }
    public required string SessionKey { get; init; }
    public required string ProviderId { get; init; }
    public required string ModelId { get; init; }
    public required string HarnessVersion { get; init; }
    public required string StopReason { get; init; }
    public long? HistoryLoadMs { get; init; }
    public long? ContextAssembleMs { get; init; }
    public Dictionary<string, long> ContextStagesMs { get; init; } = [];
    public long? LlmPrepareMs { get; init; }
    public long? CompactionMs { get; init; }
    public long ModelMs { get; init; }
    public long ToolMs { get; init; }
    public long? ProviderTtftMs { get; init; }
    public string? ProviderTtftSource { get; init; }
    public int RequestTrimmedRounds { get; init; }
    public bool Steering { get; init; }
    public int Retries { get; init; }
    public required RoundUsage[] Rounds { get; init; }
    public required ToolUse[] Tools { get; init; }
    public ToolExposure? ToolExposure { get; init; }
    public ToolSpill[] ToolSpills { get; init; } = [];
    public HookIntervention[] HookInterventions { get; init; } = [];
    public GuardrailHit[] GuardrailHits { get; init; } = [];
    // Only rules actually evaluated count towards a zero-hit window.
    public string[] EvaluatedRules { get; init; } = [];
    public int RoundCount => Rounds.Length;
    public int ToolFailureCount => Tools.Count(t => !t.Success);

    public static JsonSerializerOptions Json { get; } = new(JsonSerializerDefaults.Web)
    {
        RespectNullableAnnotations = true
    };

    public static HarnessTurn? ParseLine(string line)
    {
        try
        {
            var t = JsonSerializer.Deserialize<HarnessTurn>(line, Json);
            if (t is not { SchemaVersion: 1 } || t.CompletedAt == default ||
                new[] { t.SessionKey, t.ProviderId, t.ModelId, t.HarnessVersion, t.StopReason }.Any(string.IsNullOrWhiteSpace) ||
                t.Rounds.Where((r, i) => r is null || r.Round != i + 1 || r.Changes == null || r.Changes.Any(string.IsNullOrWhiteSpace)).Any() ||
                t.Tools.Any(u => u is null || string.IsNullOrEmpty(u.Tool)) ||
                t.ToolSpills.Any(s => s is null || string.IsNullOrWhiteSpace(s.Tool) || s.LimitBytes <= 0 ||
                    s.InlineBytes < 0 || s.OriginalBytes < s.InlineBytes) ||
                t.GuardrailHits.Any(h => h is null || string.IsNullOrWhiteSpace(h.RuleId)) ||
                t.HookInterventions.Any(h => h is null || string.IsNullOrWhiteSpace(h.Hook) || string.IsNullOrWhiteSpace(h.RuleId)) ||
                t.EvaluatedRules.Any(string.IsNullOrWhiteSpace))
                return null;
            return t;
        }
        catch (JsonException) { return null; }
    }
}

public sealed record RoundUsage(int Round, int? PromptTokens, int? CachedTokens, bool? PrefixChanged, string[] Changes)
{
    public int SpillCount { get; init; }
    public int HookCount { get; init; }
    public double? CacheHitRatio => PromptTokens is > 0 && CachedTokens is >= 0 && CachedTokens <= PromptTokens
        ? (double)CachedTokens.Value / PromptTokens.Value : null;
}

public sealed record ToolExposure(int Available, int Visible, int Evicted, int SearchCalls);
public sealed record ToolUse(int Round, string Tool, bool Success, string? ErrorFingerprint = null);
public sealed record ToolSpill(int Round, string Tool, int OriginalBytes, int InlineBytes, int LimitBytes,
    bool ReadBack, bool Reran);
public sealed record HookIntervention(int Round, string Hook, string RuleId, bool RewroteOutput,
    string Tool, string? ErrorFingerprint = null);
public sealed record GuardrailHit(int Round, string RuleId);
