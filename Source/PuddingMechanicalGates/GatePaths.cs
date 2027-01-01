namespace PuddingMechanicalGates;

internal static class GatePaths
{
    internal static readonly StringComparison Comparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    internal static bool ValidRelative(string? path) =>
        !string.IsNullOrWhiteSpace(path) && !path.Any(char.IsControl) &&
        path.IndexOfAny([':', '*', '?', '\\']) < 0 &&
        path.Split('/').All(part => part is not ("" or "." or ".." or ".git"));

    internal static bool Contains(string scope, string path) => scope == "." ||
        path.Equals(scope, Comparison) || path.StartsWith(scope + "/", Comparison);

    internal static string Root(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || !Directory.Exists(path))
            throw new InvalidDataException("An existing absolute directory is required.");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        RejectLinks(root);
        return root;
    }

    internal static void RejectLinks(string path)
    {
        for (string? current = path; current != null; current = Path.GetDirectoryName(current))
            if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException($"Linked path is not allowed: {current}");
    }

    internal static string Inside(string root, string relative)
    {
        if (relative == ".")
        {
            RejectLinks(root);
            return root;
        }
        if (!ValidRelative(relative)) throw new InvalidDataException($"Invalid checkout path: {relative}");
        var path = Path.GetFullPath(relative, root);
        if (!path.StartsWith(root + Path.DirectorySeparatorChar, Comparison))
            throw new InvalidDataException($"Outside checkout: {relative}");
        RejectLinks(path);
        return path;
    }

    // Check both halves of Git's registration before starting even a read-only Git child.
    internal static string Validate(string repository, string workspace, MechanicalGateRequest request)
    {
        var root = Root(request.Worktree);
        if (root.Equals(repository, Comparison) || root.Equals(workspace, Comparison) ||
            workspace.StartsWith(root + Path.DirectorySeparatorChar, Comparison) ||
            !IsCommit(request.HeadCommit) || !IsCommit(request.BaseCommit) ||
            string.IsNullOrWhiteSpace(request.Branch) || request.WriteScopes is not { Length: > 0 } ||
            request.WriteScopes.Any(s => s != "." && !ValidRelative(s)))
            throw new InvalidDataException("Require an isolated worktree, branch, full commit IDs and normalized WriteScopes.");

        var file = Path.Combine(root, ".git");
        var main = Path.Combine(repository, ".git", "worktrees");
        var admin = ReadPointer(file, "gitdir: ");
        if (!string.Equals(Path.GetDirectoryName(admin), main, Comparison) ||
            !ReadPointer(Path.Combine(admin, "gitdir"), "").Equals(file, Comparison) ||
            !ReadPointer(Path.Combine(admin, "commondir"), "").Equals(Path.Combine(repository, ".git"), Comparison))
            throw new InvalidDataException("Worktree is not registered by the assigned repository.");
        return root;
    }

    private static bool IsCommit(string? value) => value is { Length: 40 or 64 } && value.All(Uri.IsHexDigit);

    private static string ReadPointer(string file, string prefix)
    {
        if (!File.Exists(file) || new FileInfo(file).Length > 4096)
            throw new InvalidDataException("Expected a linked Git worktree.");
        RejectLinks(file);
        var line = File.ReadAllText(file).TrimEnd('\r', '\n');
        if (!line.StartsWith(prefix, StringComparison.Ordinal)) throw new InvalidDataException("Invalid gitdir.");
        return Path.GetFullPath(line[prefix.Length..], Path.GetDirectoryName(file)!);
    }
}
