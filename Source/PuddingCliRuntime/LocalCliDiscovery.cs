using System.Diagnostics;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace PuddingCliRuntime;

public sealed record LocalCliTool(string Driver, string Name, string? Executable, bool Supported);

/// <summary>Only server-selected native entry points can become hosted installations.</summary>
public sealed class LocalCliDiscovery
{
    private static readonly ConcurrentDictionary<string, (DateTime Modified, string Version)> Versions = new();
    private static readonly (string Driver, string Name, string Command)[] Drivers =
        [("dsh", "DSH", "dsh"), ("codex", "Codex", "codex"), ("antigravity", "反重力", "agy"), ("claude", "Claude Code", "claude")];

    public static IReadOnlyList<LocalCliTool> Scan(IEnumerable<string>? searchPath = null, bool includeKnownLocations = true)
    {
        var dirs = (searchPath ?? (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            .Select(p => p.Trim().Trim('"')).Where(Path.IsPathFullyQualified).ToArray();
        return Drivers.Select(d =>
        {
            var name = OperatingSystem.IsWindows() ? d.Command + ".exe" : d.Command;
            var paths = dirs.SelectMany(p => CandidatesOnPath(p, d.Driver, name));
            if (includeKnownLocations) paths = Known(d.Driver, name).Concat(paths);
            return new LocalCliTool(d.Driver, d.Name, paths.FirstOrDefault(File.Exists), d.Driver != "claude");
        }).ToArray();
    }

    private static IEnumerable<string> CandidatesOnPath(string directory, string driver, string executable)
    {
        yield return Path.Combine(directory, executable);
        if (!OperatingSystem.IsWindows()) yield break;
        if (driver == "dsh") yield return Path.Combine(directory, "DeepSeek Harness.exe");
        if (driver == "codex")
            foreach (var path in NpmCodex(directory, executable)) yield return path;
        if (driver == "claude") yield return Path.Combine(directory, "claude.cmd");
    }

    private static IEnumerable<string> NpmCodex(string directory, string executable)
    {
        var arm = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64;
        var npm = Path.Combine(directory, "node_modules", "@openai", "codex");
        var vendor = Path.Combine("vendor", (arm ? "aarch64" : "x86_64") + "-pc-windows-msvc", "codex", executable);
        yield return Path.Combine(npm, vendor);
        yield return Path.Combine(npm, "node_modules", "@openai", arm ? "codex-win32-arm64" : "codex-win32-x64", vendor);
    }

    // Store updates replace a versioned WindowsApps directory. Never substitute a
    // PATH/npm executable or a different publisher for an approved package.
    internal static string ResolveCodexPackage(string executable)
    {
        if (!OperatingSystem.IsWindows() || File.Exists(executable)) return executable;
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps");
        return NewerCodexPackage(executable, root, CodexPackages().Where(File.Exists)) ?? executable;
    }

    internal static string? NewerCodexPackage(string original, string root, IEnumerable<string> registered)
    {
        (Version Version, string Architecture)? Parse(string file)
        {
            var package = Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(file))));
            if (package is null || !string.Equals(file, Path.Combine(root, package, "app", "resources", "codex.exe"),
                StringComparison.OrdinalIgnoreCase)) return null;
            var parts = package.Split('_');
            if (parts is not ["OpenAI.Codex", var version, "x64" or "arm64", "", "2p2nqsd0c76g0"] ||
                !Version.TryParse(version, out var parsed) || parsed.Revision < 0) return null;
            return (parsed, parts[2]);
        }

        if (Parse(original) is not { } old) return null;
        string? selected = null;
        var latest = old.Version;
        foreach (var path in registered)
            if (Parse(path) is { } next && next.Architecture == old.Architecture && next.Version > latest)
            {
                selected = path;
                latest = next.Version;
            }
        return selected;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static IEnumerable<string> CodexPackages()
    {
        using var packages = Registry.CurrentUser.OpenSubKey(@"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages");
        foreach (var id in (packages?.GetSubKeyNames() ?? []).Where(id => id.StartsWith("OpenAI.Codex_", StringComparison.OrdinalIgnoreCase)
                     && id.EndsWith("__2p2nqsd0c76g0", StringComparison.OrdinalIgnoreCase)).OrderDescending())
        {
            using var package = packages!.OpenSubKey(id);
            if (package?.GetValue("PackageRootFolder") is string root && Path.IsPathFullyQualified(root)
                && string.Equals(Path.GetFileName(root), id, StringComparison.OrdinalIgnoreCase))
                yield return Path.Combine(root, "app", "resources", "codex.exe");
        }
    }

    private static IEnumerable<string> Known(string driver, string executable)
    {
        var user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        yield return Path.Combine(user, ".local", "bin", executable);
        if (!OperatingSystem.IsWindows()) yield break;
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (driver == "dsh") yield return Path.Combine(local, "Programs", "DeepSeek Harness", "DeepSeek Harness.exe");
        if (driver == "antigravity") yield return Path.Combine(local, "agy", "bin", executable);
        if (driver == "codex")
        {
            foreach (var path in CodexPackages()) yield return path;
            foreach (var path in NpmCodex(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm"), executable))
                yield return path;
        }
    }

    public static async Task<string?> VersionAsync(LocalCliTool tool, bool allowProbe, CancellationToken ct)
    {
        if (tool.Executable is not { } path) return null;
        try
        {
            if (tool.Driver == "claude" && Path.GetExtension(path).Equals(".cmd", StringComparison.OrdinalIgnoreCase))
            {
                var metadata = Path.Combine(Path.GetDirectoryName(path)!, "node_modules", "@anthropic-ai", "claude-code", "package.json");
                using var package = JsonDocument.Parse(await File.ReadAllTextAsync(metadata, ct));
                return package.RootElement.TryGetProperty("version", out var v) ? v.GetString() : null;
            }
            var modified = File.GetLastWriteTimeUtc(path);
            if (Versions.TryGetValue(path, out var cached) && cached.Modified == modified) return cached.Version;
            var version = FileVersionInfo.GetVersionInfo(path).ProductVersion;
            if (!string.IsNullOrWhiteSpace(version) && version != "0.0.0.0") return version;
            if (!allowProbe || Path.GetFileName(path).Equals("DeepSeek Harness.exe", StringComparison.OrdinalIgnoreCase)) return null;
            using var process = new Process { StartInfo = new(path, "--version") { UseShellExecute = false,
                CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
                WorkingDirectory = Path.GetDirectoryName(path)! } };
            if (!process.Start()) return null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                process.StandardInput.Close();
                var line = await process.StandardOutput.ReadLineAsync(timeout.Token);
                await process.WaitForExitAsync(timeout.Token);
                var match = Regex.Match(line ?? "", @"\b\d+\.\d+(?:\.\d+)*(?:[-+][\w.-]+)?");
                if (process.ExitCode != 0 || !match.Success) return null;
                Versions[path] = (modified, match.Value);
                return match.Value;
            }
            finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or UnauthorizedAccessException or JsonException) { return null; }
    }
}
