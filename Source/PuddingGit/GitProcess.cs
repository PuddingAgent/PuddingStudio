using System.Diagnostics;

namespace PuddingGit;

public sealed class GitReadException(string code) : IOException(code)
{
    public string Code { get; } = code;
}

public sealed record GitReadLimits(TimeSpan Timeout, int MaxBytes = 2 * 1024 * 1024)
{
    public static GitReadLimits Default { get; } = new(TimeSpan.FromSeconds(10));
}

internal sealed record GitOutput(int Exit, string Text, bool Truncated);

// Never accept command lines or environment overrides from callers. Stderr can include host paths.
internal sealed class GitProcess(string root, GitReadLimits limits)
{
    internal Task<GitOutput> RunAsync(CancellationToken ct, params string[] args) =>
        RestrictedProcess.RunAsync("git", root, limits, info => Configure(info, args), ct);

    internal Task<GitOutput> WithInputAsync(string input, CancellationToken ct, params string[] args) =>
        RestrictedProcess.RunAsync("git", root, limits, info => Configure(info, args), ct, input);

    internal static void Configure(ProcessStartInfo info, string[] args, bool write = false)
    {
        foreach (string key in info.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
            info.Environment.Remove(key);
        info.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        info.Environment["GIT_CONFIG_GLOBAL"] = "/dev/null";
        info.Environment["GIT_TERMINAL_PROMPT"] = "0";
        info.Environment["GIT_NO_LAZY_FETCH"] = "1";
        info.Environment["LC_ALL"] = "C";
        if (!write) info.ArgumentList.Add("--no-optional-locks");
        foreach (var arg in new[] {
            "--no-pager", "--no-replace-objects", "--literal-pathspecs",
            "-c", "core.hooksPath=/dev/null", "-c", "core.fsmonitor=false",
            "-c", "protocol.allow=never", "-c", "core.quotePath=false", "-c", "color.ui=false",
            "-c", "log.showSignature=false", "-c", "submodule.recurse=false",
            "-c", "commit.gpgSign=false", "-c", "maintenance.auto=false", "-c", "gc.auto=0",
            "-c", "core.untrackedCache=false", "-c", "core.longpaths=true"
        }) info.ArgumentList.Add(arg);
        foreach (var arg in args) info.ArgumentList.Add(arg);
    }
}
