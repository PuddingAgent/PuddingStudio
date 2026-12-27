namespace Pudding.TestCommon;

/// <summary>
/// Match case-sensitive assembly restrictions. A name also covers its dot-separated
/// children, while a prefix covers every spelling that begins with the prefix.
/// </summary>
public static class AssemblyNameFilter
{
    public static string[] FindViolations(IEnumerable<string> candidates, string[] names, string[] prefixes) =>
        candidates
            .Where(name => !string.IsNullOrEmpty(name) &&
                (prefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal)) ||
                 names.Any(root => name == root || name.StartsWith(root + ".", StringComparison.Ordinal))))
            .Order(StringComparer.Ordinal)
            .ToArray();
}
