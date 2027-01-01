using System.Text;
using System.Text.RegularExpressions;

namespace PuddingMechanicalGates;

// Drain both pipes to EOF. A late compiler error can displace progress even after the budget fills.
internal sealed partial class GateDiagnostics(int maxBytes)
{
    internal const int MaxLines = 80;
    private readonly List<(int Priority, string Text, int Bytes)> lines = [];
    private int used;
    internal bool Truncated { get; private set; }
    internal string Text => string.Join('\n', lines.Select(line => line.Text));

    private const RegexOptions MarkerOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;

    [GeneratedRegex(@"(?:(?<warning>\bwarning|警告)|\berror|错误)\s+[A-Z]+\d+\b", MarkerOptions)]
    private static partial Regex CompilerSeverity();

    [GeneratedRegex(@"\b(?:error|fatal|failed|failure|\w*Exception|ERR_[A-Z0-9_]+)\b|错误|失败|异常|应输入", MarkerOptions)]
    private static partial Regex ErrorMarker();

    [GeneratedRegex(@"\b(?:CS|TS|MSB|PUDDING)\d{3,}\b", MarkerOptions)]
    private static partial Regex DiagnosticCode();

    private static int Priority(string text, bool stderr)
    {
        // A numbered warning can quote "error" in its message. Trust its severity first.
        var severity = CompilerSeverity().Match(text);
        if (severity.Success) return severity.Groups["warning"].Success ? 1 : 0;
        if (ErrorMarker().IsMatch(text)) return 0;
        if (DiagnosticCode().IsMatch(text)) return 1;
        return stderr ? 2 : 3;
    }

    internal async Task DrainAsync(Stream source, bool stderr, CancellationToken cancellation)
    {
        // ReadLineAsync can allocate an unbounded string for a single line without a newline.
        using var reader = new StreamReader(source, Encoding.UTF8, leaveOpen: true);
        var buffer = new char[4096];
        var line = new StringBuilder();
        bool afterCr = false;
        int count;
        while ((count = await reader.ReadAsync(buffer, cancellation)) > 0)
        {
            for (int i = 0; i < count; i++)
            {
                char ch = buffer[i];
                if (ch is '\r' or '\n')
                {
                    if (ch != '\n' || !afterCr) Add(line.ToString(), stderr);
                    line.Clear();
                }
                else if (line.Length < maxBytes) line.Append(ch);
                else Truncated = true;
                afterCr = ch == '\r';
            }
        }
        if (line.Length > 0) Add(line.ToString(), stderr);
    }

    private void Add(string text, bool stderr)
    {
        int priority = Priority(text, stderr);
        lock (lines)
        {
            if ((lines.Count == MaxLines || used == maxBytes) && lines[^1].Priority <= priority)
            {
                Truncated = true;
                return;
            }
            int index = lines.FindIndex(line => line.Priority > priority);
            int bytes = Encoding.UTF8.GetByteCount(text);
            used += bytes + (lines.Count == 0 ? 0 : 1);
            lines.Insert(index < 0 ? lines.Count : index, (priority, text, bytes));
            // Evict the lowest priority tail, accounting for one UTF-8 byte per line separator.
            while (lines.Count > MaxLines || used > maxBytes)
            {
                Truncated = true;
                var last = lines[^1];
                int available = last.Bytes - (used - maxBytes);
                if (lines.Count <= MaxLines && available > 0)
                {
                    string prefix = Clip(last.Text, available);
                    int kept = Encoding.UTF8.GetByteCount(prefix);
                    lines[^1] = (last.Priority, prefix, kept);
                    used -= last.Bytes - kept;
                    break;
                }
                lines.RemoveAt(lines.Count - 1);
                used -= last.Bytes + 1;
            }
        }
    }

    internal static string Clip(string text, int maxBytes)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length <= maxBytes) return text;
        while (maxBytes > 0 && (bytes[maxBytes] & 0xc0) == 0x80) maxBytes--;
        return Encoding.UTF8.GetString(bytes, 0, maxBytes);
    }
}
