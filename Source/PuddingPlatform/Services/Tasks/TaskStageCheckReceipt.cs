using System.Text.Json;
using System.Text.RegularExpressions;

namespace PuddingPlatform.Services.Tasks;

// Advisory only. Never use receipt text as a command, path or source of authority.
internal sealed record TaskDeliveryReceipt(string? Branch, string? HeadCommit, string? ChangedFilesSummary,
    string? ExecutedChecks, string[] Missing)
{
    private static readonly Regex Passed = new(
        @"(?i)(?:passed|通过)\s*[:：=]?\s*\d+|\d+\s*(?:passed|项?通过|/\s*\d+)",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);

    internal static TaskDeliveryReceipt Parse(string? content)
    {
        var fields = new Dictionary<string, string?>();
        void Read(string label, string value)
        {
            var key = label.Trim(' ', '\t', '-', '*', '|', '#', (char)96, '"')
                .Replace("_", "").Replace(" ", "").Replace("-", "").ToLowerInvariant() switch
            {
                "branch" or "分支" => "branch",
                "headcommit" or "commit" or "提交" or "提交哈希" => "head_commit",
                "changedfilessummary" or "changedfiles" or "改动文件" or "变更摘要" => "changed_files_summary",
                "executedchecks" or "checks" or "测试" or "验证" => "executed_checks",
                _ => null
            };
            if (key == null) return;
            value = value.Trim(' ', '\t', '|', '*', (char)96, '"');
            // Conflicting identities are ambiguous even if one happens to match HEAD.
            if (fields.TryGetValue(key, out var old) && old != value) fields[key] = null;
            else fields[key] = value;
        }

        var text = content?.Trim() ?? "";
        if (text.StartsWith('{'))
        {
            try
            {
                using var json = JsonDocument.Parse(text);
                foreach (var property in json.RootElement.EnumerateObject())
                    if (property.Value.ValueKind == JsonValueKind.String)
                        Read(property.Name, property.Value.GetString()!);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException) { /* Still report missing fields on malformed JSON. */ }
        }
        else
        {
            foreach (var line in text.Split(['\r', '\n', '；', ';'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                var row = line.TrimStart('|');
                var split = row.IndexOfAny([':', '：', '=', '|']);
                if (split > 0) Read(row[..split], row[(split + 1)..]);
            }
        }

        var missing = new List<string>();
        string? Field(string key, Func<string, bool> valid)
        {
            if (fields.GetValueOrDefault(key) is { Length: > 0 } value && valid(value)) return value;
            missing.Add(key);
            return null;
        }
        return new(Field("branch", TaskStageCheckBinding.ValidBranch),
            Field("head_commit", s => s.Length is >= 7 and <= 40 && s.All(char.IsAsciiHexDigit))?.ToLowerInvariant(),
            Field("changed_files_summary", s => !string.IsNullOrWhiteSpace(s)),
            Field("executed_checks", s => Passed.Match(s) is { Success: true } count &&
                s[..count.Index].Any(char.IsAsciiLetter)), missing.ToArray());
    }
}
