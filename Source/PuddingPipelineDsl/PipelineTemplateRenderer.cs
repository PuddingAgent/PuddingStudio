using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PuddingPipelineDsl;

public sealed record PipelineExpressionContext
{
    public JsonElement Input { get; init; }
    public IReadOnlyDictionary<string, JsonElement> Outputs { get; init; } = new Dictionary<string, JsonElement>();
    public string Upstream { get; init; } = "";
    public string RunId { get; init; } = "";
    public string NodeId { get; init; } = "";
}

/// <summary>对既有 JSON 值做路径查询。模板值单次替换，条件表达式只接受声明式比较。</summary>
public static partial class PipelineTemplateRenderer
{
    [GeneratedRegex(@"\{\{([^{}]*)\}\}")]
    private static partial Regex Placeholder();

    internal const string Identifier = @"[\p{L}_][\p{L}\p{Nd}_-]*";
    internal const string JsonString = @"""(?:[^""\\\x00-\x1f]|\\(?:[""\\/bfnrt]|u[0-9a-fA-F]{4}))*""";
    internal const string PathPattern = Identifier + @"(?:\.[\p{L}\p{Nd}_-]+|\[(?:[0-9]+|" + JsonString + @")\])*";

    [GeneratedRegex(@"\G(?:\.(?<field>[\p{L}\p{Nd}_-]+)|\[(?:(?<index>[0-9]+)|(?<key>" + JsonString + @"))\])")]
    private static partial Regex PathSegment();

    public static string Render(string template, PipelineExpressionContext context) =>
        Placeholder().Replace(template, match => TryResolveValue(match.Groups[1].Value.Trim(), context, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.String => value.GetString()!,
                JsonValueKind.Null => "",
                _ => value.GetRawText()
            } : "");

    public static bool TryResolveValue(string path, PipelineExpressionContext context, out JsonElement value)
    {
        value = default;
        var first = path.IndexOfAny(['.', '[']);
        var root = first < 0 ? path : path[..first];
        var selectingOutput = root == "outputs";
        var current = root switch
        {
            "input" => context.Input,
            "upstream" => JsonSerializer.SerializeToElement(context.Upstream),
            "runId" => JsonSerializer.SerializeToElement(context.RunId),
            "nodeId" => JsonSerializer.SerializeToElement(context.NodeId),
            _ => default
        };

        for (var pos = first < 0 ? path.Length : first; pos < path.Length;)
        {
            var part = PathSegment().Match(path, pos);
            if (!part.Success) return false;
            pos += part.Length;
            if (part.Groups["index"].Success)
            {
                if (selectingOutput || current.ValueKind != JsonValueKind.Array
                    || !int.TryParse(part.Groups["index"].Value, CultureInfo.InvariantCulture, out var index)
                    || index >= current.GetArrayLength()) return false;
                current = current[index];
                continue;
            }

            var key = part.Groups["field"].Value;
            if (part.Groups["key"].Success)
            {
                try { key = JsonSerializer.Deserialize<string>(part.Groups["key"].Value)!; }
                catch (JsonException) { return false; }
            }
            if (selectingOutput)
            {
                if (!context.Outputs.TryGetValue(key, out current)) return false;
                selectingOutput = false;
            }
            else if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(key, out current))
            {
                return false;
            }
        }
        value = current;
        return current.ValueKind != JsonValueKind.Undefined;
    }

    public static bool EvaluateCondition(string expression, PipelineExpressionContext context) =>
        PipelineConditionParser.Evaluate(expression, context);
}
