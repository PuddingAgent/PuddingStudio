using System.Globalization;
using System.Text.Json;

namespace PuddingPipelineDsl;

/// <summary>端口语义色调；前端据此着色，不再各自硬编码。</summary>
public enum PipelinePortTone
{
    Success,
    Warning,
    Danger,
    Neutral,
    Branch
}

/// <summary>组件的控制流出口，连线经 <see cref="PipelineEdgeSpec.EffectiveSourcePort"/> 引用其 Id。</summary>
public sealed record PipelinePortSpec(string Id, string Label, PipelinePortTone Tone);

/// <summary>
/// 组件输出端口目录：前后端共用的单一真源。
/// 每个组件只暴露语义上真实存在的分支；异常口 failed 对不天然会失败的组件默认关闭，
/// 通过节点 Config["enableErrorPort"]="true" 开启。动态端口（分类器选项、打分阈值）由 Config 推导。
/// </summary>
public static partial class PipelinePortCatalog
{
    public const string EnableErrorPortKey = "enableErrorPort";
    public const string ChoicesJsonKey = "choicesJson";
    public const string ThresholdKey = "threshold";
    public const string ChoicePortPrefix = "choice:";
    public const string FallbackPortId = "fallback";

    public static readonly PipelinePortSpec Completed = new(PipelineEdgeOutcomes.Completed, "完成", PipelinePortTone.Success);
    public static readonly PipelinePortSpec Rejected = new(PipelineEdgeOutcomes.Rejected, "打回", PipelinePortTone.Warning);
    public static readonly PipelinePortSpec NeedHuman = new(PipelineEdgeOutcomes.NeedHuman, "人工", PipelinePortTone.Warning);
    public static readonly PipelinePortSpec Failed = new(PipelineEdgeOutcomes.Failed, "失败", PipelinePortTone.Danger);

    public static IReadOnlyList<PipelinePortSpec> GetOutputPorts(
        string? kind, IReadOnlyDictionary<string, string>? config = null, bool includeLegacyRejected = false)
    {
        config ??= new Dictionary<string, string>(StringComparer.Ordinal);
        var errorPort = IsEnabled(config, EnableErrorPortKey);
        var ports = new List<PipelinePortSpec>();

        switch (CanonicalKind(kind))
        {
            case PipelineNodeKinds.SubAgent:
            case PipelineNodeKinds.MainAgent:
                ports.Add(Completed with { Label = "交付完成" });
                ports.Add(NeedHuman);
                ports.Add(Failed);
                if (includeLegacyRejected || IsEnabled(config, "enableRejectPort"))
                    ports.Add(Rejected);
                return ports;
            case PipelineNodeKinds.HumanGate:
                ports.Add(Completed with { Label = "批准" });
                ports.Add(Rejected);
                return ports;
            case PipelineNodeKinds.Checker:
                ports.Add(Completed with { Label = "放行" });
                ports.Add(Rejected);
                ports.Add(NeedHuman);
                return ports;
            case PipelineNodeKinds.CodeExec:
            case PipelineNodeKinds.Workflow:
            case PipelineNodeKinds.HttpRequest:
            case PipelineNodeKinds.Tool:
                ports.Add(Completed with { Label = "成功" });
                ports.Add(Failed);
                return ports;
            case PipelineNodeKinds.Judge:
                ports.Add(new("true", "为真", PipelinePortTone.Success));
                ports.Add(new("false", "为假", PipelinePortTone.Danger));
                if (!config.TryGetValue("allowUncertain", out var allow) || !string.Equals(allow?.Trim(), "false", StringComparison.OrdinalIgnoreCase))
                    ports.Add(new("uncertain", "不确定", PipelinePortTone.Warning));
                break;
            case PipelineNodeKinds.Scorer:
                if (TryGetScorerThreshold(config, out _))
                {
                    ports.Add(new("pass", "达标", PipelinePortTone.Success));
                    ports.Add(new("belowThreshold", "未达标", PipelinePortTone.Danger));
                }
                else
                {
                    ports.Add(Completed with { Label = "输出" });
                }
                break;
            case PipelineNodeKinds.Classifier:
                foreach (var label in ParseChoiceLabels(config))
                    ports.Add(new(ChoicePortPrefix + label, label, PipelinePortTone.Branch));
                ports.Add(new(FallbackPortId, "其他", PipelinePortTone.Neutral));
                break;
            case PipelineNodeKinds.Condition:
                ports.Add(new("true", "True", PipelinePortTone.Success));
                ports.Add(new("false", "False", PipelinePortTone.Danger));
                break;
            case PipelineNodeKinds.Counter:
                ports.Add(new("withinLimit", "未超限", PipelinePortTone.Success));
                ports.Add(new("exceeded", "已超限", PipelinePortTone.Danger));
                break;
            case PipelineNodeKinds.Delay:
            case PipelineNodeKinds.Transform:
            case PipelineNodeKinds.EventEmit:
            default:
                ports.Add(Completed);
                break;
        }

        if (errorPort)
            ports.Add(Failed with { Label = "异常" });
        return ports;
    }

    /// <summary>判断给定出口 id 是否为该组件当前合法端口。</summary>
    public static bool IsValidOutputPort(
        string? kind, string? portId, IReadOnlyDictionary<string, string>? config = null) =>
        GetOutputPorts(kind, config).Any(p =>
            string.Equals(p.Id, string.IsNullOrWhiteSpace(portId) ? PipelineEdgeOutcomes.Completed : portId,
                StringComparison.OrdinalIgnoreCase));

    private static bool IsEnabled(IReadOnlyDictionary<string, string> config, string key) =>
        config.TryGetValue(key, out var v) && string.Equals(v?.Trim(), "true", StringComparison.OrdinalIgnoreCase);

    public static bool TryGetScorerThreshold(IReadOnlyDictionary<string, string> config, out double threshold)
    {
        if (!config.TryGetValue(ThresholdKey, out var raw))
            config.TryGetValue("passThreshold", out raw);
        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out threshold)
            && double.IsFinite(threshold);
    }

    public static bool TryGetJudgeThresholds(IReadOnlyDictionary<string, string> config, out double low, out double high)
    {
        low = 0.35;
        high = 0.65;
        return (!config.TryGetValue("falseThreshold", out var l) || double.TryParse(l, NumberStyles.Float, CultureInfo.InvariantCulture, out low))
            && (!config.TryGetValue("trueThreshold", out var h) || double.TryParse(h, NumberStyles.Float, CultureInfo.InvariantCulture, out high))
            && low is >= 0 and <= 1 && high is >= 0 and <= 1
            && (low < high || config.TryGetValue("allowUncertain", out var flag) && bool.TryParse(flag, out var enabled) && !enabled);
    }

    public static bool IsErrorOrFallbackPort(string portId) =>
        portId.Equals(PipelineEdgeOutcomes.Failed, StringComparison.OrdinalIgnoreCase)
        || portId.Equals(PipelineEdgeOutcomes.NeedHuman, StringComparison.OrdinalIgnoreCase)
        || portId.Equals(PipelineEdgeOutcomes.Deferred, StringComparison.OrdinalIgnoreCase);

    public static bool IsLoopbackCapableEdge(PipelineEdgeSpec edge) => edge.IsLoopback
        || string.Equals(edge.TargetPort, "feedback", StringComparison.OrdinalIgnoreCase)
        || string.Equals(edge.EffectiveSourcePort, PipelineEdgeOutcomes.Rejected, StringComparison.OrdinalIgnoreCase);

    public static IReadOnlyList<string> ParseChoiceLabels(IReadOnlyDictionary<string, string> config)
    {
        if (!config.TryGetValue(ChoicesJsonKey, out var json) || string.IsNullOrWhiteSpace(json))
            return Array.Empty<string>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind switch
            {
                JsonValueKind.Object => doc.RootElement.EnumerateObject()
                    .Select(p => p.Name.Trim()).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                JsonValueKind.Array => doc.RootElement.EnumerateArray()
                    .Where(e => e.ValueKind == JsonValueKind.String)
                    .Select(e => e.GetString()!.Trim()).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                _ => Array.Empty<string>()
            };
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }
}
