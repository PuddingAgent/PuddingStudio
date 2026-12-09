using System.Globalization;
using System.Text;
using System.Text.Json;

namespace PuddingPipelineDsl;

/// <summary>
/// 零第三方依赖的结构化 YAML ⇄ JSON 转换器（专用于 Workflow 契约 IR v3/v3.1）：
/// - ToYaml：将 PipelineGraphDocument 规范输出为易读的缩进 YAML；
/// - YamlToJson：解析块级映射、嵌套对象、块级列表（含对象列表）、行内数组/对象、注释与标量。
/// </summary>
public static class PipelineYamlConverter
{
    public static string ToYaml(PipelineGraphDocument document)
    {
        var json = PipelineDslJson.Serialize(document);
        using var parsed = JsonDocument.Parse(json);
        var sb = new StringBuilder();
        WriteYamlElement(parsed.RootElement, sb, indent: 0, isListItem: false);
        return sb.ToString().TrimEnd() + "\n";
    }

    public static string YamlToJson(string yaml)
    {
        var lines = PreprocessLines(yaml);
        if (lines.Count == 0)
            return "{}";

        var index = 0;
        var root = ParseNode(lines, ref index, lines[0].Indent);
        return JsonSerializer.Serialize(root, new JsonSerializerOptions { WriteIndented = true });
    }

    // ─── JSON -> YAML ─────────────────────────────────────────────────────

    private static void WriteYamlElement(JsonElement el, StringBuilder sb, int indent, bool isListItem)
    {
        var pad = new string(' ', indent);
        switch (el.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var props = el.EnumerateObject().Where(p => p.Value.ValueKind != JsonValueKind.Null).ToList();
                if (props.Count == 0)
                {
                    sb.Append(isListItem ? "{}\n" : $"{pad}{{}}\n");
                    return;
                }

                for (var i = 0; i < props.Count; i++)
                {
                    var prop = props[i];
                    var prefix = (isListItem && i == 0) ? string.Empty : pad;
                    var key = FormatKey(prop.Name);
                    if (IsScalarOrEmptyCollection(prop.Value))
                    {
                        sb.Append(prefix).Append(key).Append(": ");
                        WriteInlineValue(prop.Value, sb);
                        sb.Append('\n');
                    }
                    else
                    {
                        sb.Append(prefix).Append(key).Append(":\n");
                        WriteYamlElement(prop.Value, sb, indent + 2, isListItem: false);
                    }
                }
                break;
            }
            case JsonValueKind.Array:
            {
                var items = el.EnumerateArray().ToList();
                if (items.Count == 0)
                {
                    sb.Append(isListItem ? "[]\n" : $"{pad}[]\n");
                    return;
                }

                foreach (var item in items)
                {
                    if (IsScalarOrEmptyCollection(item))
                    {
                        sb.Append(pad).Append("- ");
                        WriteInlineValue(item, sb);
                        sb.Append('\n');
                    }
                    else if (item.ValueKind == JsonValueKind.Object)
                    {
                        sb.Append(pad).Append("- ");
                        WriteYamlElement(item, sb, indent + 2, isListItem: true);
                    }
                    else
                    {
                        sb.Append(pad).Append("-\n");
                        WriteYamlElement(item, sb, indent + 2, isListItem: false);
                    }
                }
                break;
            }
            default:
                sb.Append(isListItem ? string.Empty : pad);
                WriteInlineValue(el, sb);
                sb.Append('\n');
                break;
        }
    }

    private static bool IsScalarOrEmptyCollection(JsonElement el) =>
        el.ValueKind switch
        {
            JsonValueKind.Object => !el.EnumerateObject().Any(p => p.Value.ValueKind != JsonValueKind.Null),
            JsonValueKind.Array => el.GetArrayLength() == 0,
            _ => true
        };

    private static void WriteInlineValue(JsonElement el, StringBuilder sb)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.Object:
                sb.Append("{}");
                break;
            case JsonValueKind.Array:
                sb.Append("[]");
                break;
            case JsonValueKind.String:
                sb.Append(FormatScalarString(el.GetString() ?? string.Empty));
                break;
            case JsonValueKind.True:
                sb.Append("true");
                break;
            case JsonValueKind.False:
                sb.Append("false");
                break;
            case JsonValueKind.Number:
                sb.Append(el.GetRawText());
                break;
            default:
                sb.Append("null");
                break;
        }
    }

    private static string FormatKey(string key) =>
        key.All(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '.')
            ? key
            : JsonSerializer.Serialize(key);

    private static string FormatScalarString(string value)
    {
        if (value.Length == 0)
            return "\"\"";
        if (value.Contains('\n') || value.Contains('\r') || value.Contains(':') || value.Contains('#')
            || value.Contains('"') || value.Contains('\'') || value.StartsWith(' ') || value.EndsWith(' ')
            || value.StartsWith('-') || value.StartsWith('[') || value.StartsWith('{')
            || value.Equals("true", StringComparison.OrdinalIgnoreCase)
            || value.Equals("false", StringComparison.OrdinalIgnoreCase)
            || value.Equals("null", StringComparison.OrdinalIgnoreCase)
            || double.TryParse(value, NumberStyles.Any, CultureInfo.InvariantCulture, out _))
        {
            return JsonSerializer.Serialize(value);
        }
        return value;
    }

    // ─── YAML -> JSON ─────────────────────────────────────────────────────

    private sealed record YamlLine(int LineNumber, int Indent, string Content);

    private static List<YamlLine> PreprocessLines(string yaml)
    {
        var result = new List<YamlLine>();
        var rawLines = yaml.Replace("\r\n", "\n").Split('\n');
        for (var i = 0; i < rawLines.Length; i++)
        {
            var line = rawLines[i];
            var stripped = StripCommentOutsideQuotes(line);
            if (string.IsNullOrWhiteSpace(stripped))
                continue;
            var trimStart = stripped.TrimStart(' ');
            if (trimStart.StartsWith("---", StringComparison.Ordinal) || trimStart.StartsWith("...", StringComparison.Ordinal))
                continue;

            var indent = stripped.Length - trimStart.Length;
            result.Add(new YamlLine(i + 1, indent, trimStart.TrimEnd()));
        }
        return result;
    }

    private static string StripCommentOutsideQuotes(string line)
    {
        var inSingle = false;
        var inDouble = false;
        var escaped = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (escaped) { escaped = false; continue; }
            if (c == '\\' && inDouble) { escaped = true; continue; }
            if (c == '\'' && !inDouble) { inSingle = !inSingle; continue; }
            if (c == '"' && !inSingle) { inDouble = !inDouble; continue; }
            if (c == '#' && !inSingle && !inDouble && (i == 0 || char.IsWhiteSpace(line[i - 1])))
                return line[..i];
        }
        return line;
    }

    private static object? ParseNode(List<YamlLine> lines, ref int index, int expectedIndent)
    {
        if (index >= lines.Count)
            return null;

        var current = lines[index];
        if (current.Content.StartsWith("- ", StringComparison.Ordinal) || current.Content == "-")
            return ParseSequence(lines, ref index, expectedIndent);

        return ParseMapping(lines, ref index, expectedIndent);
    }

    private static List<object?> ParseSequence(List<YamlLine> lines, ref int index, int seqIndent)
    {
        var list = new List<object?>();
        while (index < lines.Count)
        {
            var line = lines[index];
            if (line.Indent < seqIndent)
                break;
            if (line.Indent > seqIndent)
                throw new JsonException($"YAML 第 {line.LineNumber} 行缩进异常。");
            if (!(line.Content == "-" || line.Content.StartsWith("- ", StringComparison.Ordinal)))
                break;

            var rest = line.Content.Length > 2 ? line.Content[2..].TrimStart() : string.Empty;
            index++;

            if (string.IsNullOrEmpty(rest))
            {
                if (index < lines.Count && lines[index].Indent > seqIndent)
                    list.Add(ParseNode(lines, ref index, lines[index].Indent));
                else
                    list.Add(null);
            }
            else if (TrySplitKeyValue(rest, out var firstKey, out var firstVal))
            {
                // 列表项内联对象：- key: value 后接同缩进字段
                var obj = new Dictionary<string, object?>(StringComparer.Ordinal);
                var itemIndent = seqIndent + 2;
                AssignMappingEntry(obj, firstKey, firstVal, lines, ref index, itemIndent);
                while (index < lines.Count && lines[index].Indent >= itemIndent)
                {
                    if (lines[index].Indent > itemIndent)
                        throw new JsonException($"YAML 第 {lines[index].LineNumber} 行对象缩进不对齐。");
                    if (!TrySplitKeyValue(lines[index].Content, out var k, out var v))
                        break;
                    index++;
                    AssignMappingEntry(obj, k, v, lines, ref index, itemIndent);
                }
                list.Add(obj);
            }
            else
            {
                list.Add(ParseScalarOrInline(rest));
            }
        }
        return list;
    }

    private static Dictionary<string, object?> ParseMapping(List<YamlLine> lines, ref int index, int mapIndent)
    {
        var map = new Dictionary<string, object?>(StringComparer.Ordinal);
        while (index < lines.Count)
        {
            var line = lines[index];
            if (line.Indent < mapIndent)
                break;
            if (line.Indent > mapIndent)
                throw new JsonException($"YAML 第 {line.LineNumber} 行映射缩进异常。");
            if (line.Content.StartsWith("- ", StringComparison.Ordinal) || line.Content == "-")
                break;
            if (!TrySplitKeyValue(line.Content, out var key, out var val))
                throw new JsonException($"YAML 第 {line.LineNumber} 行缺少 ':' 分隔符：{line.Content}");

            index++;
            AssignMappingEntry(map, key, val, lines, ref index, mapIndent);
        }
        return map;
    }

    private static void AssignMappingEntry(
        Dictionary<string, object?> target,
        string key,
        string rawVal,
        List<YamlLine> lines,
        ref int index,
        int parentIndent)
    {
        if (string.IsNullOrEmpty(rawVal))
        {
            if (index < lines.Count && lines[index].Indent > parentIndent)
                target[key] = ParseNode(lines, ref index, lines[index].Indent);
            else if (index < lines.Count && lines[index].Indent == parentIndent
                && (lines[index].Content.StartsWith("- ", StringComparison.Ordinal) || lines[index].Content == "-"))
                target[key] = ParseSequence(lines, ref index, parentIndent);
            else
                target[key] = null;
        }
        else if (rawVal is "|" or ">")
        {
            var block = new List<string>();
            var blockIndent = index < lines.Count ? lines[index].Indent : parentIndent + 2;
            while (index < lines.Count && lines[index].Indent >= blockIndent && lines[index].Indent > parentIndent)
            {
                block.Add(lines[index].Content);
                index++;
            }
            target[key] = rawVal == ">" ? string.Join(" ", block) : string.Join("\n", block);
        }
        else
        {
            target[key] = ParseScalarOrInline(rawVal);
        }
    }

    private static bool TrySplitKeyValue(string text, out string key, out string val)
    {
        var inSingle = false;
        var inDouble = false;
        var escaped = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (escaped) { escaped = false; continue; }
            if (c == '\\' && inDouble) { escaped = true; continue; }
            if (c == '\'' && !inDouble) { inSingle = !inSingle; continue; }
            if (c == '"' && !inSingle) { inDouble = !inDouble; continue; }
            if (c == ':' && !inSingle && !inDouble && (i + 1 == text.Length || char.IsWhiteSpace(text[i + 1])))
            {
                key = Unquote(text[..i].Trim());
                val = text[(i + 1)..].Trim();
                return key.Length > 0;
            }
        }
        key = string.Empty;
        val = string.Empty;
        return false;
    }

    private static object? ParseScalarOrInline(string raw)
    {
        var t = raw.Trim();
        if (t == "{}") return new Dictionary<string, object?>();
        if (t == "[]") return new List<object?>();
        if (t.Equals("null", StringComparison.OrdinalIgnoreCase) || t == "~") return null;
        if (t.Equals("true", StringComparison.OrdinalIgnoreCase)) return true;
        if (t.Equals("false", StringComparison.OrdinalIgnoreCase)) return false;

        if ((t.StartsWith('{') && t.EndsWith('}')) || (t.StartsWith('[') && t.EndsWith(']')))
        {
            try
            {
                var normalized = t.StartsWith('{')
                    ? DeclarativeJsPipelineCompiler.NormalizeInlineObjectOrArray(t)
                    : t;
                using var doc = JsonDocument.Parse(normalized);
                return JsonElementToObject(doc.RootElement);
            }
            catch
            {
                // 回退为原字符串
            }
        }

        if ((t.StartsWith('"') && t.EndsWith('"') && t.Length >= 2)
            || (t.StartsWith('\'') && t.EndsWith('\'') && t.Length >= 2))
        {
            return Unquote(t);
        }

        if (long.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l))
            return l;
        if (double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
            return d;

        return t;
    }

    private static object? JsonElementToObject(JsonElement el) =>
        el.ValueKind switch
        {
            JsonValueKind.Object => el.EnumerateObject().ToDictionary(p => p.Name, p => JsonElementToObject(p.Value), StringComparer.Ordinal),
            JsonValueKind.Array => el.EnumerateArray().Select(JsonElementToObject).ToList(),
            JsonValueKind.String => el.GetString(),
            JsonValueKind.Number => el.TryGetInt64(out var l) ? l : el.GetDouble(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null
        };

    private static string Unquote(string s)
    {
        if (s.Length >= 2 && s[0] == '"' && s[^1] == '"')
        {
            try { return JsonSerializer.Deserialize<string>(s) ?? string.Empty; }
            catch { return s[1..^1]; }
        }
        if (s.Length >= 2 && s[0] == '\'' && s[^1] == '\'')
            return s[1..^1].Replace("''", "'");
        return s;
    }
}
