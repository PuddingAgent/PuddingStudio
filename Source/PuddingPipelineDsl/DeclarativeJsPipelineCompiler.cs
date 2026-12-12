using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PuddingPipelineDsl;

public sealed record PipelineValidationResult(bool IsValid, IReadOnlyList<string> Errors, IReadOnlyList<string> TopologicalOrder);

public static class PipelineDocumentValidator
{
    public static PipelineValidationResult Validate(PipelineGraphDocument doc)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(doc.GraphId))
            errors.Add("graphId 不能为空。");
        if (string.IsNullOrWhiteSpace(doc.Title))
            errors.Add("title 不能为空。");
        if (doc.Nodes is null || doc.Edges is null)
            return new(false, [.. errors, "nodes 与 edges 必须是数组。"], []);
        if (doc.Nodes.Count == 0)
            errors.Add("流水线至少需要包含一个节点。");

        var legacyRejected = doc.Edges.Where(e => e is not null && string.IsNullOrWhiteSpace(e.SourcePort)
                && string.Equals(e.Outcome, PipelineEdgeOutcomes.Rejected, StringComparison.OrdinalIgnoreCase))
            .Select(e => e.FromNodeId).ToHashSet(StringComparer.Ordinal);
        var inputs = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        var outputs = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var node in doc.Nodes)
        {
            if (string.IsNullOrWhiteSpace(node?.NodeId))
            {
                errors.Add("存在空 nodeId。");
                continue;
            }
            var component = PipelinePortCatalog.FindComponent(node.Kind);
            if (!inputs.TryAdd(node.NodeId, component?.InputPorts ?? ["in"]))
            {
                errors.Add($"重复的 nodeId: '{node.NodeId}'。");
                continue;
            }
            var config = node.Config;
            if (config is null)
            {
                errors.Add($"节点 '{node.NodeId}' 的 config 必须是对象。");
                continue;
            }
            outputs[node.NodeId] = PipelinePortCatalog.GetOutputPorts(node.Kind, config, legacyRejected.Contains(node.NodeId))
                .Select(p => p.Id).ToArray();
            if (component?.Kind == PipelineNodeKinds.Workflow)
            {
                try { PipelineWorkflowCall.Parse(doc.GraphId, config); }
                catch (InvalidOperationException ex) { errors.Add($"节点 '{node.NodeId}'：{ex.Message}"); }
            }
            if (component?.Kind == PipelineNodeKinds.Scorer && (config.ContainsKey("threshold") || config.ContainsKey("passThreshold"))
                && !PipelinePortCatalog.TryGetScorerThreshold(config, out _))
                errors.Add($"节点 '{node.NodeId}' 的打分阈值必须为有限数值。");
            if (component?.Kind == PipelineNodeKinds.Judge && (!PipelinePortCatalog.TryGetJudgeThresholds(config, out _, out _)
                || config.TryGetValue("allowUncertain", out var allow) && !bool.TryParse(allow, out _)))
                errors.Add($"节点 '{node.NodeId}' 的阈值必须在 0..1 内，allowUncertain 必须为布尔值。启用 uncertain 时要求 falseThreshold < trueThreshold。");
            if (node.OutputSchemaJson is not null)
            {
                try
                {
                    using var schema = JsonDocument.Parse(node.OutputSchemaJson);
                    if (schema.RootElement.ValueKind is not (JsonValueKind.Object or JsonValueKind.True or JsonValueKind.False))
                        errors.Add($"节点 '{node.NodeId}' 的 outputSchemaJson 必须是对象或布尔值。");
                }
                catch (JsonException) { errors.Add($"节点 '{node.NodeId}' 的 outputSchemaJson 不是有效 JSON。"); }
            }
        }

        var nodeIds = inputs.Keys;
        var inDegree = nodeIds.ToDictionary(id => id, _ => 0, StringComparer.Ordinal);
        var adjacency = nodeIds.ToDictionary(id => id, _ => new List<string>(), StringComparer.Ordinal);

        var edgeIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var edge in doc.Edges)
        {
            if (edge is null || string.IsNullOrWhiteSpace(edge.FromNodeId) || string.IsNullOrWhiteSpace(edge.ToNodeId))
            {
                errors.Add($"边 '{edge?.EdgeId}' 缺少起点或终点。");
                continue;
            }
            if (string.IsNullOrWhiteSpace(edge.EdgeId) || !edgeIds.Add(edge.EdgeId))
                errors.Add($"边标识 '{edge.EdgeId}' 为空或重复。每条连线需要唯一的 edgeId。");
            if (!outputs.TryGetValue(edge.FromNodeId, out var fromPorts))
                errors.Add($"边 '{edge.EdgeId}' 的起点 '{edge.FromNodeId}' 不存在。");
            else if (!fromPorts.Contains(edge.EffectiveSourcePort, StringComparer.OrdinalIgnoreCase))
                errors.Add($"边 '{edge.EdgeId}' 的源节点 '{edge.FromNodeId}' 不支持出口 '{edge.EffectiveSourcePort}'，合法出口为 {string.Join(", ", fromPorts)}。");
            if (!inputs.TryGetValue(edge.ToNodeId, out var toPorts))
                errors.Add($"边 '{edge.EdgeId}' 的终点 '{edge.ToNodeId}' 不存在。");
            else if (!toPorts.Contains(edge.TargetPort, StringComparer.OrdinalIgnoreCase))
                errors.Add($"边 '{edge.EdgeId}' 的目标节点 '{edge.ToNodeId}' 不支持入口 '{edge.TargetPort}'，合法入口为 {string.Join(", ", toPorts)}。");

            if (PipelinePortCatalog.IsLoopbackCapableEdge(edge))
            {
                if (edge.MaxRetries is < 1 or > 10)
                    errors.Add($"回环边 '{edge.EdgeId}' 的 maxRetries 必须在 1..10 范围内。");
            }
            else if (fromPorts is not null && toPorts is not null)
            {
                adjacency[edge.FromNodeId].Add(edge.ToNodeId);
                inDegree[edge.ToNodeId]++;
            }
        }

        // Kahn 拓扑排序环检测（DAG 强约束）
        var queue = new Queue<string>(inDegree.Where(kv => kv.Value == 0).Select(kv => kv.Key));
        var topo = new List<string>();
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            topo.Add(cur);
            foreach (var next in adjacency[cur])
            {
                inDegree[next]--;
                if (inDegree[next] == 0)
                    queue.Enqueue(next);
            }
        }

        if (nodeIds.Count > 0 && topo.Count != nodeIds.Count)
            errors.Add("工作流前向边存在环。如需有限回环，请标记 isLoopback 或使用 feedback 入口，并设置 maxRetries。");

        return new PipelineValidationResult(errors.Count == 0, errors, topo);
    }
}

public sealed record PipelineDslCompileResult(
    bool Success,
    PipelineGraphDocument? Document,
    string? NormalizedJson,
    IReadOnlyList<string> Errors);

/// <summary>
/// 安全的声明式 JSON / JS 工作流 DSL 编译器（ADR-100 D8）：
/// 绝不执行 eval 或动态脚本；支持标准 JSON IR v3 及声明式 JS（`export default definePipeline({...})`、
/// 注释、单引号、无引号属性名、尾随逗号），编译校验为不可变 JSON IR v3。
/// </summary>
public static partial class DeclarativeJsPipelineCompiler
{
    private static readonly Regex ForbiddenPattern = BuildForbiddenRegex();

    // 配置、模板与 JSON Schema 字符串里的英文单词是数据，只检查字符串外的语法。
    [GeneratedRegex(""" "(?:[^"\\]|\\.)*" | '(?:[^'\\]|\\.)*' | (?<forbidden>\b(?:eval|Function|require|import|process|globalThis|window|document|fetch|XMLHttpRequest|child_process|fs|while|for|new\s+Function)\b|=>) """, RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex BuildForbiddenRegex();

    public static PipelineDslCompileResult Compile(string source, string language = "auto")
    {
        if (string.IsNullOrWhiteSpace(source))
            return Fail("工作流定义源码不能为空。");

        var trimmed = source.Trim();
        var lang = language.Trim().ToLowerInvariant();
        if (lang == "auto")
        {
            if (trimmed.StartsWith('{'))
                lang = "json";
            else if (trimmed.StartsWith("export default", StringComparison.Ordinal)
                || trimmed.StartsWith("module.exports", StringComparison.Ordinal)
                || trimmed.StartsWith("definePipeline", StringComparison.Ordinal)
                || trimmed.StartsWith("//", StringComparison.Ordinal)
                || trimmed.StartsWith("/*", StringComparison.Ordinal))
                lang = "js";
            else
                lang = "yaml";
        }

        string jsonText;
        if (lang == "json")
        {
            jsonText = trimmed;
        }
        else if (lang is "yaml" or "yml")
        {
            try
            {
                jsonText = PipelineYamlConverter.YamlToJson(trimmed);
            }
            catch (Exception ex)
            {
                return Fail($"YAML 工作流解析失败：{ex.Message}");
            }
        }
        else if (lang is "js" or "javascript" or "ts" or "typescript")
        {
            var cleaned = StripJsComments(trimmed);
            var forbidden = ForbiddenPattern.Matches(cleaned).FirstOrDefault(match => match.Groups["forbidden"].Success);
            if (forbidden is not null)
            {
                return Fail($"检测到被禁止的动态脚本语法 '{forbidden.Value}'：声明式 JS 工作流禁止可执行代码或外部调用，仅允许声明对象结构。");
            }

            if (!TryExtractObjectLiteral(cleaned, out var objectLiteral, out var extractError))
                return Fail(extractError!);

            jsonText = NormalizeJsObjectLiteralToJson(objectLiteral);
        }
        else
        {
            return Fail($"不支持的工作流 DSL 语言 '{language}'，仅支持 yaml / json / js / csharp(Fluent SDK)。");
        }

        try
        {
            var doc = JsonSerializer.Deserialize<PipelineGraphDocument>(jsonText, PipelineDslJson.Options);
            if (doc is null)
                return Fail("工作流反序列化为空对象。");

            var validation = PipelineDocumentValidator.Validate(doc);
            if (!validation.IsValid)
                return new PipelineDslCompileResult(false, null, null, validation.Errors);

            var normalized = PipelineDslJson.Serialize(doc);
            return new PipelineDslCompileResult(true, doc, normalized, Array.Empty<string>());
        }
        catch (JsonException ex)
        {
            return Fail($"工作流语法解析失败：{ex.Message}");
        }
    }

    private static PipelineDslCompileResult Fail(string error)
        => new(false, null, null, [error]);

    private static string StripJsComments(string input)
    {
        var sb = new StringBuilder(input.Length);
        var inSingle = false;
        var inDouble = false;
        var escaped = false;

        for (var i = 0; i < input.Length; i++)
        {
            var c = input[i];
            var next = i + 1 < input.Length ? input[i + 1] : '\0';

            if (escaped)
            {
                sb.Append(c);
                escaped = false;
                continue;
            }

            if (c == '\\' && (inSingle || inDouble))
            {
                sb.Append(c);
                escaped = true;
                continue;
            }

            if (!inDouble && c == '\'')
            {
                inSingle = !inSingle;
                sb.Append(c);
                continue;
            }

            if (!inSingle && c == '"')
            {
                inDouble = !inDouble;
                sb.Append(c);
                continue;
            }

            if (!inSingle && !inDouble)
            {
                if (c == '/' && next == '/')
                {
                    while (i < input.Length && input[i] != '\n') i++;
                    sb.Append('\n');
                    continue;
                }
                if (c == '/' && next == '*')
                {
                    i += 2;
                    while (i + 1 < input.Length && !(input[i] == '*' && input[i + 1] == '/')) i++;
                    i++;
                    continue;
                }
            }

            sb.Append(c);
        }

        return sb.ToString();
    }

    private static bool TryExtractObjectLiteral(string cleaned, out string literal, out string? error)
    {
        var text = cleaned.Trim();
        if (text.StartsWith("export default", StringComparison.Ordinal))
            text = text["export default".Length..].Trim();
        else if (text.StartsWith("module.exports", StringComparison.Ordinal))
        {
            var eq = text.IndexOf('=');
            if (eq >= 0) text = text[(eq + 1)..].Trim();
        }

        if (text.EndsWith(';'))
            text = text[..^1].Trim();

        if (text.StartsWith("definePipeline", StringComparison.Ordinal))
        {
            var open = text.IndexOf('(');
            var close = text.LastIndexOf(')');
            if (open < 0 || close <= open)
            {
                literal = string.Empty;
                error = "definePipeline(...) 括号不匹配。";
                return false;
            }
            text = text[(open + 1)..close].Trim();
        }

        if (!text.StartsWith('{') || !text.EndsWith('}'))
        {
            literal = string.Empty;
            error = "声明式 JS 工作流必须导出单个顶层对象字面量或 definePipeline({...})。";
            return false;
        }

        literal = text;
        error = null;
        return true;
    }

    internal static string NormalizeInlineObjectOrArray(string jsLiteral)
        => NormalizeJsObjectLiteralToJson(jsLiteral);

    private static string NormalizeJsObjectLiteralToJson(string jsObject)
    {
        // 1. 将单引号字符串安全转换为双引号 JSON 字符串
        var sb = new StringBuilder(jsObject.Length + 64);
        var inDouble = false;
        var inSingle = false;
        var escaped = false;

        for (var i = 0; i < jsObject.Length; i++)
        {
            var c = jsObject[i];
            if (escaped)
            {
                if (inSingle && c == '\'') sb.Append('\'');
                else sb.Append('\\').Append(c);
                escaped = false;
                continue;
            }

            if (c == '\\' && (inSingle || inDouble))
            {
                escaped = true;
                continue;
            }

            if (!inDouble && c == '\'')
            {
                inSingle = !inSingle;
                sb.Append('"');
                continue;
            }

            if (!inSingle && c == '"')
            {
                inDouble = !inDouble;
                sb.Append('"');
                continue;
            }

            if (inSingle && c == '"')
            {
                sb.Append("\\\"");
                continue;
            }

            sb.Append(c);
        }

        // 2. 给未加引号的标识符属性名补上双引号（只作用于引号之外的 `{ key:` 或 `, key:`）
        var quotedKeys = QuoteUnquotedKeys(sb.ToString());

        // 3. 去除对象/数组末尾的尾随逗号
        return RemoveTrailingCommas(quotedKeys);
    }

    private static string QuoteUnquotedKeys(string text)
    {
        var sb = new StringBuilder(text.Length + 64);
        var inString = false;
        var escaped = false;

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (escaped) { sb.Append(c); escaped = false; continue; }
            if (c == '\\' && inString) { sb.Append(c); escaped = true; continue; }
            if (c == '"') { inString = !inString; sb.Append(c); continue; }

            if (!inString && (char.IsLetter(c) || c == '_' || c == '$'))
            {
                // 检查前一个非空白字符是否为 '{' 或 ','
                var prevIdx = sb.Length - 1;
                while (prevIdx >= 0 && char.IsWhiteSpace(sb[prevIdx])) prevIdx--;
                var canBeKey = prevIdx >= 0 && (sb[prevIdx] == '{' || sb[prevIdx] == ',');

                var end = i;
                while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] is '_' or '$'))
                    end++;
                var afterIdent = end;
                while (afterIdent < text.Length && char.IsWhiteSpace(text[afterIdent]))
                    afterIdent++;

                if (canBeKey && afterIdent < text.Length && text[afterIdent] == ':')
                {
                    sb.Append('"').Append(text, i, end - i).Append('"');
                    i = end - 1;
                    continue;
                }
            }

            sb.Append(c);
        }

        return sb.ToString();
    }

    private static string RemoveTrailingCommas(string text)
    {
        var sb = new StringBuilder(text.Length);
        var inString = false;
        var escaped = false;

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (escaped) { sb.Append(c); escaped = false; continue; }
            if (c == '\\' && inString) { sb.Append(c); escaped = true; continue; }
            if (c == '"') { inString = !inString; sb.Append(c); continue; }

            if (!inString && c == ',')
            {
                var next = i + 1;
                while (next < text.Length && char.IsWhiteSpace(text[next])) next++;
                if (next < text.Length && (text[next] == '}' || text[next] == ']'))
                    continue;
            }

            sb.Append(c);
        }

        return sb.ToString();
    }
}
