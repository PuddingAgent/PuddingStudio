using System.Text.RegularExpressions;

namespace PuddingCliRuntime;

/// <summary>Find an unambiguous native thread in a single interrupted generation without reading its conversation.</summary>
internal static class CliNativeThread
{
    public static string? Find(string generation, string driver)
    {
        try
        {
            var root = new DirectoryInfo(generation);
            if (!Local(root)) return null;
            var handles = Candidates(root, driver).Take(2).ToArray();
            return handles.Length == 1 ? handles[0] : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private static bool Local(FileSystemInfo item) => item.Exists && !item.Attributes.HasFlag(FileAttributes.ReparsePoint);

    private static IEnumerable<string> Candidates(DirectoryInfo root, string driver)
    {
        if (driver == "codex")
        {
            foreach (var file in root.EnumerateFiles("rollout-*.jsonl"))
            {
                var id = Path.GetFileNameWithoutExtension(file.Name)["rollout-".Length..];
                if (Guid.TryParseExact(id, "D", out _) && Local(file) && file.Length > 0) yield return id;
            }
        }
        if (driver != "dsh") yield break;
        // DSH stores one canonical log per session under sessions/<project>/<session-id>/.
        var sessions = new DirectoryInfo(Path.Combine(root.FullName, "sessions"));
        if (!Local(sessions)) yield break;
        foreach (var project in sessions.EnumerateDirectories().Where(Local))
        foreach (var session in project.EnumerateDirectories().Where(Local))
        {
            var id = session.Name;
            if (!id.StartsWith("session-", StringComparison.Ordinal) || !Guid.TryParseExact(id["session-".Length..], "D", out _))
                continue;
            if (session.EnumerateFiles("session*.jsonl*").Any(file =>
                Regex.IsMatch(file.Name, @"^session(?:\.v[0-9]+)?\.jsonl(?:\.zstd)?\z") && Local(file) && file.Length > 0))
                yield return id;
        }
    }
}
