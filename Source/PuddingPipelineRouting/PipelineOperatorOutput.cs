using System.Text.Json;
using PuddingPipelineDsl;

namespace PuddingPipelineRouting;

/// <summary>Typed operator result passed to the engine for persistence and routing.</summary>
public sealed record PipelineOperatorOutput(string FiredPort, JsonElement Output)
{
    public static PipelineOperatorOutput Judge(IReadOnlyDictionary<string, string> config, double probability,
        double? confidence = null, string? reason = null)
    {
        if (!double.IsFinite(probability) || probability is < 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(probability));
        if (!PipelinePortCatalog.TryGetJudgeThresholds(config, out var low, out var high))
            throw new ArgumentException("Invalid judge thresholds.", nameof(config));
        var ports = PipelinePortCatalog.GetOutputPorts(PipelineNodeKinds.Judge, config);
        var uncertain = ports.Any(p => p.Id == "uncertain");
        var verdict = probability >= high ? "true" : !uncertain || probability <= low ? "false" : "uncertain";
        return new(verdict, JsonSerializer.SerializeToElement(new { verdict, probability, confidence, reason }));
    }

    public static PipelineOperatorOutput Scorer(IReadOnlyDictionary<string, string> config, double score,
        double? confidence = null, string? rationale = null)
    {
        if (!double.IsFinite(score)) throw new ArgumentOutOfRangeException(nameof(score));
        double? threshold = null;
        if (PipelinePortCatalog.TryGetScorerThreshold(config, out var value)) threshold = value;
        else if (config.ContainsKey("threshold") || config.ContainsKey("passThreshold"))
            throw new ArgumentException("Invalid scorer threshold.", nameof(config));
        bool? passed = threshold.HasValue ? score >= threshold.Value : null;
        var port = passed switch { true => "pass", false => "belowThreshold", null => PipelineEdgeOutcomes.Completed };
        return new(port, JsonSerializer.SerializeToElement(new { score, threshold, passed, confidence, rationale }));
    }

    public static PipelineOperatorOutput Classifier(IReadOnlyDictionary<string, string> config, string? choice,
        double? confidence = null)
    {
        var label = PipelinePortCatalog.ParseChoiceLabels(config)
            .FirstOrDefault(item => string.Equals(item, choice?.Trim(), StringComparison.OrdinalIgnoreCase));
        var port = label is null ? PipelinePortCatalog.FallbackPortId : PipelinePortCatalog.ChoicePortPrefix + label;
        return new(port, JsonSerializer.SerializeToElement(new { category = label ?? choice, port, confidence }));
    }
}
