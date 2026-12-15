using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PuddingRuntime.Services.Skills;

namespace PuddingRuntime.Services.AgentLoop;

/// <summary>Project only the private Markdown note. Structured GoalRun fields remain authoritative.</summary>
internal static partial class GoalNoteProjection
{
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    [GeneratedRegex(@"必须|不得|禁止|严禁|红线|约束|限制|授权|审批|不可|不能|切勿|不要|\b(must|never|forbidden|do not|approval|constraints?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Constraint();

    [GeneratedRegex(@"目标|当前|进度|阻塞|待办|下一步|未完成|下一轮|^[-*] \[ \]|\b(goal|current|progress|blocked|next|todo)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Focus();

    internal static SkillResult Project(string args, SkillResult result, out string? revision, out string? progress)
    {
        revision = progress = null;
        if (!result.Success || result.ContentParts is { Count: > 0 }) return result;
        try
        {
            if (JsonNode.Parse(result.Output) is not JsonObject note || note["status"]?.ToString() != "ok"
                || note["content"]?.GetValue<string>() is not { Length: > 0 } text) return result;
            revision = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..12];
            if (note["iterations_started"]?.GetValue<int>() is >= 0 and var n
                && note["max_iterations"]?.GetValue<int>() is > 0 and var max) progress = $"{n}/{max}";
            if (text.Length < 900 || note["truncated"]?.GetValue<bool>() == true
                || JsonNode.Parse(args) is not JsonObject request
                || request.Any(kv => kv.Key.Equals("full", StringComparison.OrdinalIgnoreCase)
                    && kv.Value?.GetValue<bool>() == true)) return result;

            var lines = text.ReplaceLineEndings("\n").Split('\n');
            var selected = new SortedSet<int>();
            int length = 0;
            void Take(int index, bool mandatory = false)
            {
                if (index >= lines.Length || string.IsNullOrWhiteSpace(lines[index])) return;
                if (!mandatory && length + lines[index].Length > 680) return;
                if (selected.Add(index)) length += lines[index].Length + 1;
            }

            // Give each active section a slot before counting the soft limit. A constraint-heavy
            // history must never crowd out the heading and body of the latest next step.
            Take(0, true);
            var sections = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                var match = Focus().Match(lines[i]);
                if (!match.Success) continue;
                var heading = lines[i].TrimStart().StartsWith('#');
                var pin = heading && sections.Add(match.Value);
                Take(i, pin);
                if (pin)
                {
                    int next = i + 1;
                    while (next < lines.Length && string.IsNullOrWhiteSpace(lines[next])) next++;
                    Take(next, true);
                }
            }
            for (int i = 0; i < lines.Length; i++)
                if (Constraint().IsMatch(lines[i])) Take(i, true);
            for (int i = 1; i < Math.Min(6, lines.Length); i++) Take(i);
            for (int i = lines.Length - 1; i > 0 && length < 550; i--) Take(i);
            if (length > text.Length * 0.7 || selected.Count <= 1) return result;
            note["content"] = string.Join('\n', selected.Select(i => $"{i + 1} {lines[i]}"));
            note["note_revision"] = revision;
            note["partial"] = true;
            note["read_more"] = "按行摘录，执行前核对缺失的约束或步骤用 goal_read(full=true) 读取原文。";
            return result with { Output = note.ToJsonString(Json) };
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException or FormatException)
        {
            return result;
        }
    }
}
