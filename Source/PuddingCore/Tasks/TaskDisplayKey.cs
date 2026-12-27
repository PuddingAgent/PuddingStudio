using System.Globalization;

namespace PuddingCode.Tasks;

/// <summary>Only recognize board numbers. Leave opaque IDs, including all-numeric GUIDs, untouched.</summary>
public readonly record struct TaskDisplayKey(long Number, long? Subtask)
{
    public static TaskDisplayKey? Parse(string? input)
    {
        if (string.IsNullOrWhiteSpace(input) || input.Length == 32 && input.All(char.IsAsciiHexDigit))
            return null;

        var text = input.Trim();
        var marked = text[0] is '#' or '＃';
        if (!marked && !text.All(c => char.IsAsciiDigit(c) || c is >= '０' and <= '９' or '_' or '＿' || char.IsWhiteSpace(c)))
            return null;
        if (text.Length > 64) throw Invalid();

        var digits = new string(text.Skip(marked ? 1 : 0).Where(c => !char.IsWhiteSpace(c))
            .Select(c => c switch
            {
                >= '０' and <= '９' => (char)(c - '０' + '0'),
                '＿' => '_',
                _ => c
            }).ToArray());
        var parts = digits.Split('_');
        if (parts.Length > 2) throw Invalid();
        return new(Positive(parts[0]), parts.Length == 2 ? Positive(parts[1]) : null);

        static long Positive(string part) =>
            long.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : throw Invalid();
        static TaskStoreException Invalid() => new(TaskErrorCode.PolicyInvalid,
            "任务编号格式有误。请使用 #444、#444_02 或完整的 32 位 taskId。") { DisplayKeyCandidates = [] };
    }

    public override string ToString() => Subtask is { } sub
        ? FormattableString.Invariant($"#{Number}_{sub:D2}")
        : FormattableString.Invariant($"#{Number}");
}
