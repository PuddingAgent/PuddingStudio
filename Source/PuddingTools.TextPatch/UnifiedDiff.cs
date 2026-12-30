using System.Text.RegularExpressions;

namespace PuddingTools.TextPatch;

public sealed record UnifiedDiffParseResult(bool Success, IReadOnlyList<UnifiedDiffFile> Files, string? Error)
{
    public static UnifiedDiffParseResult Ok(IReadOnlyList<UnifiedDiffFile> files) => new(true, files, null);
    public static UnifiedDiffParseResult Fail(string error) => new(false, [], error);
}

public sealed record UnifiedDiffApplyResult(bool Success, string? Content, string? Error)
{
    public static UnifiedDiffApplyResult Ok(string content) => new(true, content, null);
    public static UnifiedDiffApplyResult Fail(string error) => new(false, null, error);
}

public sealed record UnifiedDiffFile(string Path, IReadOnlyList<UnifiedDiffHunk> Hunks);

public sealed record UnifiedDiffHunk(int OldStart, int OldCount, int NewStart, int NewCount, IReadOnlyList<UnifiedDiffLine> Lines);

public sealed record UnifiedDiffLine(char Kind, string Text);

public static class UnifiedDiffParser
{
    private static readonly Regex s_hunkHeader = new(
        @"^@@ -(?<oldStart>\d+)(?:,(?<oldCount>\d+))? \+(?<newStart>\d+)(?:,(?<newCount>\d+))? @@",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static UnifiedDiffParseResult Parse(string patchText)
    {
        // 2026-08-22 模型倾向适配：模型训练先验常直接输出 Codex 风格
        // （*** Begin Patch / *** Update File）。工具迁就模型：自动转译为
        // unified diff，而不是报错让模型猜格式。实测该混淆造成 3 类失败/次 run。
        if (CodexPatchTranslator.LooksLikeCodexPatch(patchText))
        {
            var (unified, error) = CodexPatchTranslator.Translate(patchText);
            if (error is not null)
                return UnifiedDiffParseResult.Fail(error);
            patchText = unified!;
        }

        var lines = patchText.Replace("\r\n", "\n").Split('\n');
        var files = new List<UnifiedDiffFile>();
        string? currentPath = null;
        var hunks = new List<UnifiedDiffHunk>();
        var i = 0;

        while (i < lines.Length)
        {
            var line = lines[i];
            if (line.StartsWith("--- ", StringComparison.Ordinal))
            {
                if (currentPath is not null)
                {
                    files.Add(new UnifiedDiffFile(currentPath, hunks));
                    hunks = [];
                }

                if (i + 1 >= lines.Length || !lines[i + 1].StartsWith("+++ ", StringComparison.Ordinal))
                    return UnifiedDiffParseResult.Fail("Unified diff file header must include matching +++ line.");

                currentPath = CleanDiffPath(lines[i + 1][4..].Trim());
                if (string.IsNullOrWhiteSpace(currentPath) || currentPath == "/dev/null")
                    return UnifiedDiffParseResult.Fail("Unified diff creates new files or uses an empty target path; file_patch patch_text currently patches existing files only.");

                i += 2;
                continue;
            }

            if (line.StartsWith("@@ ", StringComparison.Ordinal))
            {
                if (currentPath is null)
                    return UnifiedDiffParseResult.Fail("Unified diff hunk appeared before a file header.");

                var match = s_hunkHeader.Match(line);
                if (!match.Success)
                    return UnifiedDiffParseResult.Fail($"Invalid unified diff hunk header: {line}");

                var hunkLines = new List<UnifiedDiffLine>();
                i++;
                while (i < lines.Length &&
                       !lines[i].StartsWith("@@ ", StringComparison.Ordinal) &&
                       !lines[i].StartsWith("--- ", StringComparison.Ordinal))
                {
                    var hunkLine = lines[i];
                    if (hunkLine.Length == 0)
                    {
                        hunkLines.Add(new UnifiedDiffLine(' ', string.Empty));
                        i++;
                        continue;
                    }

                    var kind = hunkLine[0];
                    if (kind is not (' ' or '+' or '-'))
                    {
                        if (hunkLine.StartsWith("\\ No newline at end of file", StringComparison.Ordinal))
                        {
                            i++;
                            continue;
                        }

                        return UnifiedDiffParseResult.Fail($"Invalid unified diff hunk line: {hunkLine}");
                    }

                    hunkLines.Add(new UnifiedDiffLine(kind, hunkLine[1..]));
                    i++;
                }

                hunks.Add(new UnifiedDiffHunk(
                    int.Parse(match.Groups["oldStart"].Value),
                    ParseOptionalCount(match.Groups["oldCount"].Value),
                    int.Parse(match.Groups["newStart"].Value),
                    ParseOptionalCount(match.Groups["newCount"].Value),
                    hunkLines));
                continue;
            }

            i++;
        }

        if (currentPath is not null)
            files.Add(new UnifiedDiffFile(currentPath, hunks));

        if (files.Count == 0)
            return UnifiedDiffParseResult.Fail("No files found in unified diff.");
        if (files.Any(f => f.Hunks.Count == 0))
            return UnifiedDiffParseResult.Fail("Unified diff file has no hunks.");

        return UnifiedDiffParseResult.Ok(files);
    }

    private static int ParseOptionalCount(string value) =>
        string.IsNullOrWhiteSpace(value) ? 1 : int.Parse(value);

    private static string CleanDiffPath(string path)
    {
        var tabIndex = path.IndexOf('\t');        if (tabIndex >= 0)
            path = path[..tabIndex];
        if (path.StartsWith("a/", StringComparison.Ordinal) || path.StartsWith("b/", StringComparison.Ordinal))
            path = path[2..];
        return path.Trim();
    }
}

public static class UnifiedDiffApplier
{
    public static UnifiedDiffApplyResult Apply(string original, UnifiedDiffFile patch)
    {
        var current = original.Replace("\r\n", "\n");
        foreach (var hunk in patch.Hunks)
        {
            var expected = hunk.Lines
                .Where(line => line.Kind is ' ' or '-')
                .Select(line => line.Text)
                .ToArray();
            var replacement = hunk.Lines
                .Where(line => line.Kind is ' ' or '+')
                .Select(line => line.Text)
                .ToArray();

            var currentLines = current.Split('\n').ToList();
            var candidates = FindHunkCandidates(currentLines, expected, hunk.OldStart);
            if (candidates.Count == 0)
                return UnifiedDiffApplyResult.Fail($"Hunk for {patch.Path} starting at old line {hunk.OldStart} did not match. Re-read the file and regenerate the patch.");
            if (candidates.Count > 1)
                return UnifiedDiffApplyResult.Fail($"Hunk for {patch.Path} starting at old line {hunk.OldStart} matched {candidates.Count} locations. Add more context lines.");

            var index = candidates[0];
            currentLines.RemoveRange(index, expected.Length);
            currentLines.InsertRange(index, replacement);
            current = string.Join("\n", currentLines);
        }

        if (original.Contains("\r\n", StringComparison.Ordinal))
            current = current.Replace("\n", "\r\n");

        return UnifiedDiffApplyResult.Ok(current);
    }

    private static List<int> FindHunkCandidates(IReadOnlyList<string> lines, IReadOnlyList<string> expected, int oldStart)
    {
        var candidates = new List<int>();
        var preferred = Math.Max(0, oldStart - 1);
        if (MatchesAt(lines, expected, preferred))
            candidates.Add(preferred);

        for (var i = 0; i <= lines.Count - expected.Count; i++)
        {
            if (i == preferred)
                continue;
            if (MatchesAt(lines, expected, i))
                candidates.Add(i);
        }

        return candidates;
    }

    private static bool MatchesAt(IReadOnlyList<string> lines, IReadOnlyList<string> expected, int index)
    {
        if (index < 0 || index + expected.Count > lines.Count)
            return false;

        for (var i = 0; i < expected.Count; i++)
        {
            if (!string.Equals(lines[index + i], expected[i], StringComparison.Ordinal))
                return false;
        }

        return true;
    }
}
