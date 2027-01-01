using System.Diagnostics;
using System.Text;

namespace PuddingMechanicalGates;

internal sealed record GateCommand(string Suite, string File, string[] Args, string Directory = ".", bool Required = true)
{
    public override string ToString() => string.Join(" ", new[] { File }.Concat(Args).Select(a =>
        a.Any(char.IsWhiteSpace) || a.Contains('"') ? "\"" + a.Replace("\"", "\\\"") + "\"" : a));
}

internal sealed record GateProcessOutput(int ExitCode, string GitOutput, string Diagnostic, bool Truncated, bool TimedOut);

internal static class GateProcess
{
    public static async Task<GateProcessOutput> ExecuteAsync(string root, GateCommand command, GateOptions options,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo
        {
            WorkingDirectory = GatePaths.Inside(root, command.Directory),
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        // Hooks often leave GIT_DIR/GIT_INDEX_FILE pointing at the parent's checkout.
        foreach (var key in start.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase) ||
            k.StartsWith("PUDDING_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(key);
        foreach (var key in new[] { "OutputPath", "OutDir", "BaseOutputPath", "ArtifactsPath", "BaseIntermediateOutputPath",
                     "IntermediateOutputPath", "MSBuildProjectExtensionsPath", "INIT_CWD", "NODE_OPTIONS", "PYTHONPATH" })
            start.Environment.Remove(key);
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        if (command.File == "git" && command.Args[0] != "ls-files") start.Environment["GIT_LITERAL_PATHSPECS"] = "1";
        start.Environment["GIT_CONFIG_COUNT"] = "1";
        start.Environment["GIT_CONFIG_KEY_0"] = "core.fsmonitor";
        start.Environment["GIT_CONFIG_VALUE_0"] = "false";
        start.Environment["PYTHONUTF8"] = "1";
        start.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
        if (command.Suite == GateOptions.Frontend)
            GatePaths.Inside(root, GatePlan.Web + "/package.json");
        if (command.Suite == GateOptions.Docs)
            GatePaths.Inside(root, command.Args[0]);
        if (command.Suite == GateOptions.DotNet)
            GatePaths.Inside(root, command.Args[2]);
        start.FileName = ResolveTool(command.File, root);
        if (OperatingSystem.IsWindows() && start.FileName.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
        {
            // Only the Windows pnpm shim uses cmd. Arguments here are fixed script names or validated tokens.
            if (start.FileName.IndexOfAny(['%', '"', '!']) >= 0)
                throw new InvalidDataException("Unsupported pnpm shim path.");
            start.Arguments = $"/d /s /c \"\"{start.FileName}\" {string.Join(" ", command.Args)}\"";
            start.FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        }
        else foreach (string arg in command.Args) start.ArgumentList.Add(arg);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
        using var process = Process.Start(start) ?? throw new IOException($"Cannot start {command.File}.");
        process.StandardInput.Close();
        using var stdout = new MemoryStream();
        using var stderr = new MemoryStream();
        // Git's NUL-separated path lists must remain byte-for-byte intact, or fail closed.
        var diagnostics = command.File == "git" ? null : new GateDiagnostics(options.MaxOutputBytes);
        long bytes = 0;
        async Task Drain(Stream source, bool isStderr)
        {
            if (diagnostics != null)
            {
                await diagnostics.DrainAsync(source, isStderr, timeout.Token);
                return;
            }
            var output = isStderr ? stderr : stdout;
            var buffer = new byte[8192];
            int count;
            while ((count = await source.ReadAsync(buffer, timeout.Token)) > 0)
            {
                long offset = Interlocked.Add(ref bytes, count) - count;
                if (offset < options.MaxOutputBytes)
                    output.Write(buffer, 0, (int)Math.Min(count, options.MaxOutputBytes - offset));
            }
        }

        bool timedOut = false;
        using var registration = timeout.Token.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        });
        try
        {
            await Task.WhenAll(Drain(process.StandardOutput.BaseStream, isStderr: false),
                Drain(process.StandardError.BaseStream, isStderr: true), process.WaitForExitAsync(timeout.Token));
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            timedOut = true;
        }
        cancellation.ThrowIfCancellationRequested();
        timedOut |= timeout.IsCancellationRequested;
        int exit = timedOut ? 124 : process.ExitCode;
        if (diagnostics != null) return new(exit, "", diagnostics.Text, diagnostics.Truncated, timedOut);
        var gitOutput = Encoding.UTF8.GetString(stdout.GetBuffer(), 0, (int)stdout.Length);
        var diagnostic = Encoding.UTF8.GetString(stderr.GetBuffer(), 0, (int)stderr.Length);
        if (exit != 0 && gitOutput.Length != 0)
            diagnostic += (diagnostic.Length > 0 && !diagnostic.EndsWith('\n') ? "\n" : "") + gitOutput;
        return new(exit, gitOutput, diagnostic, bytes > options.MaxOutputBytes, timedOut);
    }

    private static string ResolveTool(string tool, string root)
    {
        // Never search the submitted directory for git.exe, python.exe etc.
        foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (!Path.IsPathFullyQualified(dir)) continue;
            var path = Path.GetFullPath(tool, dir);
            if (path.StartsWith(root + Path.DirectorySeparatorChar, GatePaths.Comparison)) continue;
            if (!OperatingSystem.IsWindows() && File.Exists(path)) return path;
            if (OperatingSystem.IsWindows() && File.Exists(path + ".exe")) return path + ".exe";
            if (OperatingSystem.IsWindows() && tool == "pnpm" && File.Exists(path + ".cmd")) return path + ".cmd";
        }
        throw new FileNotFoundException($"Cannot find {tool} on PATH.");
    }
}
