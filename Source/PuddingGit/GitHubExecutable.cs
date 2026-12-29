using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("Pudding.Components.Tests")]

namespace PuddingGit;

/// <summary>Resolve on each invocation so an existing desktop process can find a new installation.</summary>
internal sealed record GitHubExecutable(string FileName, string Source)
{
    internal static GitHubExecutable? Resolve() => OperatingSystem.IsWindows()
        ? ResolveWindows(Environment.GetEnvironmentVariable)
        : new("gh", "path");

    internal static GitHubExecutable? ResolveWindows(Func<string, string?> environment)
    {
        // Empty or relative entries must never make a checkout a source of executables.
        foreach (var entry in (environment("PATH") ?? "").Split(';', StringSplitOptions.TrimEntries))
        {
            var directory = entry.Trim('"');
            if (!Path.IsPathFullyQualified(directory)) continue;
            var file = Path.Combine(directory, "gh.exe");
            if (File.Exists(file)) return new(file, "path");
        }

        var local = environment("LOCALAPPDATA");
        var programData = environment("ProgramData");
        return Probe(local, "Microsoft", "WinGet", "Links")
            ?? WinGetPackage(local)
            ?? Probe(local, "Programs", "GitHub CLI")
            ?? Probe(environment("ProgramFiles"), "GitHub CLI")
            ?? Probe(environment("ProgramFiles(x86)"), "GitHub CLI")
            ?? Probe(environment("SCOOP"), "shims")
            ?? Probe(environment("USERPROFILE"), "scoop", "shims")
            ?? Probe(environment("SCOOP_GLOBAL"), "shims")
            ?? Probe(programData, "scoop", "shims")
            ?? Probe(environment("ChocolateyInstall"), "bin")
            ?? Probe(programData, "chocolatey", "bin");
    }

    private static GitHubExecutable? Probe(string? root, params string[] directories)
    {
        if (string.IsNullOrEmpty(root) || !Path.IsPathFullyQualified(root)) return null;
        var file = Path.Combine([root, .. directories, "gh.exe"]);
        return File.Exists(file) ? new(file, "probe") : null;
    }

    private static GitHubExecutable? WinGetPackage(string? local)
    {
        if (string.IsNullOrEmpty(local) || !Path.IsPathFullyQualified(local)) return null;
        var packages = Path.Combine(local, "Microsoft", "WinGet", "Packages");
        if (!Directory.Exists(packages)) return null;
        try
        {
            // Package suffixes identify the source, not the release. Compare the binaries.
            var latest = Directory.EnumerateDirectories(packages, "GitHub.cli_*")
                .Select(dir => new FileInfo(Path.Combine(dir, "bin", "gh.exe")))
                .Where(file => file.Exists)
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .ThenBy(file => file.FullName, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
            return latest == null ? null : new(latest.FullName, "probe");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A missing or inaccessible package directory must not mask an MSI installation.
            return null;
        }
    }
}
