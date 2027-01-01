using System.Text.RegularExpressions;

namespace PuddingMechanicalGates;

internal static partial class GitHygiene
{
    // Only return the path and rule, never the value that matched.
    [GeneratedRegex("""-----BEGIN (?:[A-Z0-9 ]+ )?PRIVATE KEY-----|\b(?:AKIA|ASIA)[A-Z0-9]{16}\b|\b(?:gh[pousr]_|github_pat_|sk-|xox[baprs]-)[a-zA-Z0-9_-]{16,}|\b(?:api[_-]?key|access[_-]?token|control[_-]?token|client[_-]?secret|password)["']?\s*[:=]\s*["']?[a-zA-Z0-9+/._!@=-]{12,}""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Sensitive();

    public static string Redact(string output) => Sensitive().Replace(output, "[REDACTED]");

    internal static void CheckScopes(string[] changed, string[] scopes)
    {
        foreach (var path in changed)
            if (!GatePaths.ValidRelative(path) || !scopes.Any(scope => GatePaths.Contains(scope, path)))
                throw new InvalidDataException($"WriteScopes exceeded: {path}");
    }

    // ls-tree lists the committed byte size, independent of checkout line ending conversion.
    internal static IEnumerable<string> CheckFiles(string root, string tree, int maxBytes)
    {
        foreach (var row in tree.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var entry = row.Split('\t', 2);
            var meta = entry[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (entry.Length != 2 || meta.Length != 4) throw new InvalidDataException("Incomplete git ls-tree result.");
            var path = entry[1];
            if (meta[1] == "tree") continue; // A removed file can have become a directory.
            if (meta[0] is not ("100644" or "100755"))
                throw new InvalidDataException($"Unsupported linked or nested entry: {path}");
            if (!long.TryParse(meta[3], out var size) || size > maxBytes)
                throw new InvalidDataException($"File exceeds {maxBytes} bytes: {path}");
            if (Path.GetFileName(path).Equals("package-lock.json", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Forbidden package-lock.json: {path}");
            var local = GatePaths.Inside(root, path);
            using var reader = File.OpenText(local);
            while (reader.ReadLine() is { } line)
                if (Sensitive().IsMatch(line))
                    throw new InvalidDataException($"Possible credential in {path}.");
            yield return path;
        }
    }
}
