using System.Text.Json;
using System.Text.Json.Serialization;

namespace PuddingCode.Tools;

public sealed record FilePatchArgs
{
    [ToolParam("Single file path to patch.")]
    public string? Path { get; init; }

    [ToolParam("Unified diff text to apply transactionally. When set, path/operations are ignored.")]
    [JsonPropertyName("patch_text")]
    public string? PatchText { get; init; }

    [ToolParam("Operations for the single file patch.")]
    public IReadOnlyList<FilePatchOperation>? Operations { get; init; }

    [ToolParam("Batch patches. Each item has path and operations.")]
    public IReadOnlyList<FilePatchItem>? Patches { get; init; }

    [ToolParam("Reason for patching. Required when patching agent private files.")]
    public string? Reason { get; init; }

    [ToolParam("If true, return diff preview without modifying files. Default: false (changes are applied directly; set true to preview only).")]
    public bool? DryRun { get; init; }

    [ToolParam("Optional 1-based start line to scope text replacements within this region.")]
    public int? ScopeStartLine { get; init; }

    [ToolParam("Optional 1-based end line to scope text replacements within this region.")]
    public int? ScopeEndLine { get; init; }
}

public sealed record FilePatchItem
{
    [ToolParam("File path to patch.")]
    public required string Path { get; init; }

    [ToolParam("Patch operations.")]
    public required IReadOnlyList<FilePatchOperation> Operations { get; init; }
}

[JsonConverter(typeof(FilePatchOperationJsonConverter))]
public sealed record FilePatchOperation
{
    [ToolParam("Operation type: replace, insert, delete, replace_lines, or regexReplace.")]
    public string? Type { get; init; }

    [ToolParam("Text to replace for replace operations.")]
    [JsonPropertyName("old_text")]
    public string? OldText { get; init; }

    [ToolParam("Replacement text for replace/replace_lines/insert operations.")]
    [JsonPropertyName("new_text")]
    public string? NewText { get; init; }

    [ToolParam("Replace every occurrence when true; otherwise only the first occurrence.")]
    [JsonPropertyName("replace_all")]
    public bool? ReplaceAll { get; init; }

    [ToolParam("1-based start line for insert/delete/replace_lines operations.")]
    [JsonPropertyName("start_line")]
    public int? StartLine { get; init; }

    [ToolParam("1-based end line (inclusive) for delete/replace_lines operations.")]
    [JsonPropertyName("end_line")]
    public int? EndLine { get; init; }

    [ToolParam("Regex pattern for regexReplace operations.")]
    public string? Pattern { get; init; }

    [ToolParam("Regex replacement text.")]
    public string? Replacement { get; init; }

    [ToolParam("Regex options: ignoreCase|multiline|singleline.")]
    public string? Options { get; init; }

    [ToolParam("Full content of the line immediately BEFORE the target range (whitespace-insensitive match). Used to verify correct line number and auto-correct if file shifted.")]
    [JsonPropertyName("anchor_before")]
    public string? AnchorBefore { get; init; }

    [ToolParam("Full content of the line immediately AFTER the target range (whitespace-insensitive match).")]
    [JsonPropertyName("anchor_after")]
    public string? AnchorAfter { get; init; }
}

/// <summary>
/// LLM 传参字段名不稳定：工具 schema 用 snake_case（old_text），模型时常改传 camelCase（oldText），
/// 而 [JsonPropertyName] 只认单一名，camelCase 会被静默丢弃成 null，再触发误导性的 "requires 'old_text'" 报错。
/// 本 converter 对所有字段做「大小写 + 下划线」无关匹配，两种拼写都能绑定；
/// 未知字段仍按 Disallow 契约拒绝（工具描述承诺「使用未知参数会拒绝执行」）。
/// </summary>
internal sealed class FilePatchOperationJsonConverter : JsonConverter<FilePatchOperation>
{
    public override FilePatchOperation Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException("file_patch operation must be a JSON object.");

        string? type = null, oldText = null, newText = null, pattern = null, replacement = null,
               optionsText = null, anchorBefore = null, anchorAfter = null;
        bool? replaceAll = null;
        int? startLine = null, endLine = null;

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                return new FilePatchOperation
                {
                    Type = type,
                    OldText = oldText,
                    NewText = newText,
                    ReplaceAll = replaceAll,
                    StartLine = startLine,
                    EndLine = endLine,
                    Pattern = pattern,
                    Replacement = replacement,
                    Options = optionsText,
                    AnchorBefore = anchorBefore,
                    AnchorAfter = anchorAfter,
                };
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
                throw new JsonException("Unexpected token in file_patch operation object.");

            var name = reader.GetString() ?? string.Empty;
            reader.Read();
            switch (NormalizeKey(name))
            {
                case "type": type = ReadString(ref reader, name); break;
                case "oldtext": oldText = ReadString(ref reader, name); break;
                case "newtext": newText = ReadString(ref reader, name); break;
                case "replaceall": replaceAll = ReadBool(ref reader, name); break;
                case "startline": startLine = ReadInt32(ref reader, name); break;
                case "endline": endLine = ReadInt32(ref reader, name); break;
                case "pattern": pattern = ReadString(ref reader, name); break;
                case "replacement": replacement = ReadString(ref reader, name); break;
                case "options": optionsText = ReadString(ref reader, name); break;
                case "anchorbefore": anchorBefore = ReadString(ref reader, name); break;
                case "anchorafter": anchorAfter = ReadString(ref reader, name); break;
                default:
                    throw new JsonException(
                        $"Unknown parameter '{name}' in file_patch operation. Supported: " +
                        "type, old_text/oldText, new_text/newText, replace_all/replaceAll, " +
                        "start_line/startLine, end_line/endLine, pattern, replacement, options, " +
                        "anchor_before/anchorBefore, anchor_after/anchorAfter.");
            }
        }

        throw new JsonException("Incomplete JSON object for file_patch operation.");
    }

    public override void Write(Utf8JsonWriter writer, FilePatchOperation value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        if (value.Type is not null) writer.WriteString("type", value.Type);
        if (value.OldText is not null) writer.WriteString("old_text", value.OldText);
        if (value.NewText is not null) writer.WriteString("new_text", value.NewText);
        if (value.ReplaceAll is not null) writer.WriteBoolean("replace_all", value.ReplaceAll.Value);
        if (value.StartLine is not null) writer.WriteNumber("start_line", value.StartLine.Value);
        if (value.EndLine is not null) writer.WriteNumber("end_line", value.EndLine.Value);
        if (value.Pattern is not null) writer.WriteString("pattern", value.Pattern);
        if (value.Replacement is not null) writer.WriteString("replacement", value.Replacement);
        if (value.Options is not null) writer.WriteString("options", value.Options);
        if (value.AnchorBefore is not null) writer.WriteString("anchor_before", value.AnchorBefore);
        if (value.AnchorAfter is not null) writer.WriteString("anchor_after", value.AnchorAfter);
        writer.WriteEndObject();
    }

    private static string NormalizeKey(string name) =>
        name.Replace("_", string.Empty, StringComparison.Ordinal).ToLowerInvariant();

    private static string? ReadString(ref Utf8JsonReader reader, string name) => reader.TokenType switch
    {
        JsonTokenType.String => reader.GetString(),
        JsonTokenType.Null => null,
        _ => throw new JsonException($"Parameter '{name}' in file_patch operation must be a string."),
    };

    private static bool ReadBool(ref Utf8JsonReader reader, string name) => reader.TokenType switch
    {
        JsonTokenType.True => true,
        JsonTokenType.False => false,
        _ => throw new JsonException($"Parameter '{name}' in file_patch operation must be a boolean."),
    };

    private static int ReadInt32(ref Utf8JsonReader reader, string name) => reader.TokenType switch
    {
        JsonTokenType.Number => reader.GetInt32(),
        _ => throw new JsonException($"Parameter '{name}' in file_patch operation must be a number."),
    };
}
