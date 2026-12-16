using System.IO.Enumeration;
using System.Text;
using System.Text.Json;
using Pudding.Ptc;
using PuddingCode.Tools;

namespace PuddingRuntime.Services.Tools;

/// <summary>A binding narrowed to one approved file or directory. Never accesses the live filesystem.</summary>
internal sealed class ScopedCodeFiles(PtcSourceSnapshot source, string path, bool directory) : IScopedSearchFiles
{
    public IReadOnlyList<string> RelativePaths { get; } = directory ? Below(source, path).ToArray() : [path];

    internal static IEnumerable<string> Below(PtcSourceSnapshot view, string dir)
    {
        if (!view.Contains(dir, true)) throw new InvalidDataException();
        string prefix = dir + "/";
        return dir == "." ? view.Paths : view.Paths.Where(p => p.StartsWith(prefix, StringComparison.Ordinal));
    }

    public string ReadText(string relativePath)
    {
        if (directory ? path != "." && !relativePath.StartsWith(path + "/", StringComparison.Ordinal) : relativePath != path)
            throw new InvalidDataException();
        return source.ReadText(relativePath);
    }

    internal ToolExecutionResult List(ListDirectoryArgs args, CancellationToken ct)
    {
        if (!directory || args.Path != path || args.MaxEntries is not (>= 1 and <= 64))
            return ToolExecutionResult.Fail("Invalid directory window.");
        int start = path == "." ? 0 : path.Length + 1;
        List<ListDirectoryEntry> entries = [];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        bool truncated = false;
        foreach (string file in RelativePaths)
        {
            ct.ThrowIfCancellationRequested();
            int slash = file.IndexOf('/', start);
            string name = slash == -1 ? file[start..] : file[start..slash];
            if (!seen.Add(name) || !FileSystemName.MatchesSimpleExpression(args.Pattern ?? "*", name, true)) continue;
            if (entries.Count == args.MaxEntries) { truncated = true; break; }
            entries.Add(new(name, name, slash == -1 ? "file" : "directory", null, default));
        }
        return ToolExecutionResult.Ok(JsonSerializer.Serialize(new ListDirectoryResult(path, entries.Count, truncated, entries)));
    }

    internal ToolExecutionResult Read(FileReadArgs args, CancellationToken ct)
    {
        int offset = args.OffsetLines ?? 0, limit = args.HeadLines ?? args.LimitLines ?? 0;
        if (directory || args.Path != path || offset < 0 || limit is < 1 or > 400)
            return ToolExecutionResult.Fail("Invalid file window.");
        var text = new StringBuilder();
        int lines = 0, remaining = 8192;
        string completeness = "end";
        foreach (var line in ReadText(path).AsSpan().EnumerateLines())
        {
            ct.ThrowIfCancellationRequested();
            if (offset-- > 0) continue;
            if (lines == limit) { completeness = "more"; break; }
            int bytes = Encoding.UTF8.GetByteCount(line) + (lines > 0 ? 1 : 0);
            if (bytes > remaining)
            {
                if (lines > 0) { completeness = "more"; break; }
                foreach (var rune in line.EnumerateRunes())
                {
                    if ((remaining -= rune.Utf8SequenceLength) < 0) break;
                    text.Append(rune.ToString());
                }
                completeness = "clipped";
                break;
            }
            remaining -= bytes;
            if (lines++ > 0) text.Append('\n');
            text.Append(line);
        }
        return ToolExecutionResult.Ok(JsonSerializer.Serialize(new { text = text.ToString(), completeness }));
    }
}
