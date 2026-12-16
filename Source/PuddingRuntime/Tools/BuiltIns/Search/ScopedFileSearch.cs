using System.IO.Enumeration;
using System.Text.Json;
using PuddingCode.Tools;

namespace PuddingRuntime.Services.Tools;

/// <summary>Search only the supplied names and handles. Never fall back to an index or directory walk.</summary>
internal static class ScopedFileSearch
{
    private static IEnumerable<string> Select(IScopedSearchFiles files, string? pattern, CancellationToken ct)
    {
        foreach (string path in files.RelativePaths)
        {
            ct.ThrowIfCancellationRequested();
            if (FileSystemName.MatchesSimpleExpression(pattern ?? "*.cs", Path.GetFileName(path), ignoreCase: true))
                yield return path;
        }
    }

    internal static ToolExecutionResult Find(IScopedSearchFiles files, string? pattern, int? max, CancellationToken ct)
    {
        if (max is not (>= 1 and <= 64)) return ToolExecutionResult.Fail("Invalid search limit.");
        var hits = Select(files, pattern, ct).Take(max.Value + 1).ToArray();
        return ToolExecutionResult.Ok(JsonSerializer.Serialize(new
        {
            paths = hits.Take(max.Value), truncated = hits.Length > max.Value
        }));
    }

    internal static ToolExecutionResult Grep(IScopedSearchFiles files, string? query, string? pattern,
        int? max, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query) || max is not (>= 1 and <= 64))
            return ToolExecutionResult.Fail("Invalid search criteria.");
        var matches = new List<object>();
        foreach (string path in Select(files, pattern, ct))
        {
            int line = 0;
            foreach (var text in files.ReadText(path).AsSpan().EnumerateLines())
            {
                ct.ThrowIfCancellationRequested();
                line++;
                if (!text.Contains(query, StringComparison.Ordinal)) continue;
                if (matches.Count == max.Value) return Result(true);
                int length = Math.Min(120, text.Length);
                if (char.IsHighSurrogate(text[length - 1])) length--;
                matches.Add(new { path, line, text = text[..length].ToString(), clipped = length < text.Length });
            }
        }
        return Result(false);

        ToolExecutionResult Result(bool truncated) =>
            ToolExecutionResult.Ok(JsonSerializer.Serialize(new { matches, truncated }));
    }
}
