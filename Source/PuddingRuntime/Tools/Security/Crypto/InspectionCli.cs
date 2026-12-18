using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using PuddingCode.Tools;

namespace PuddingRuntime.Tools.Security.Crypto;

internal static class InspectionCli
{
    internal static readonly IReadOnlyDictionary<string, string> Commands = new Dictionary<string, string>
    {
        ["dotnet_decompile"] = "ilspycmd",
        ["java_class"] = "javap",
        ["bin_strings"] = "strings",
        ["bin_disasm"] = "objdump"
    };

    // Never search the target directory, relative PATH entries, or shell wrappers.
    internal static string? Resolve(string name)
    {
        var binary = OperatingSystem.IsWindows() ? name + ".exe" : name;
        foreach (var entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            var folder = entry.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(folder) || Inspection.IsRemote(folder)) continue;
            try
            {
                if (OperatingSystem.IsWindows() && new DriveInfo(Path.GetPathRoot(folder)!).DriveType == DriveType.Network)
                    continue;
                var path = Path.Combine(folder, binary);
                if (File.Exists(path) && (OperatingSystem.IsWindows() ||
                    (File.GetUnixFileMode(path) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0))
                    return path;
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { }
        }
        return null;
    }

    internal static ProcessStartInfo StartInfo(string exe, string action, string path)
    {
        var info = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(exe)!,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true
        };
        string[] options = action switch
        {
            "dotnet_decompile" => ["--disable-updatecheck"],
            "java_class" when path.EndsWith(".class", StringComparison.OrdinalIgnoreCase) => ["-c", "-p"],
            "bin_strings" => ["-a"],
            "bin_disasm" => ["-d"],
            _ => throw new ArgumentException()
        };
        foreach (var option in options)
            info.ArgumentList.Add(option);
        info.ArgumentList.Add(path);
        return info;
    }

    internal static async Task<ToolExecutionResult> RunAsync(string exe, string action, string path, CancellationToken ct)
    {
        using var process = new Process { StartInfo = StartInfo(exe, action, path) };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        try
        {
            if (!process.Start())
                return Inspection.Fail(action, "cli_unavailable", available: false);
        }
        catch (Win32Exception)
        {
            return Inspection.Fail(action, "cli_unavailable", available: false);
        }

        try
        {
            process.StandardInput.Close();
            var output = CaptureAsync(process.StandardOutput.BaseStream, token);
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            await Task.WhenAll(output, errors, process.WaitForExitAsync(token)).WaitAsync(token);
            if (process.ExitCode != 0)
                return Inspection.Fail(action, "cli_failed", available: true);
            var (raw, truncated) = await output;
            var text = ScanRules.Redact(raw);
            // Newlines, Unicode and quotes can expand considerably when encoded as JSON.
            int length = text.Length;
            while (JsonSerializer.SerializeToUtf8Bytes(text[..length]).Length > Inspection.OutputLimit - 128)
            {
                length = length * 9 / 10;
                truncated = true;
            }
            if (length > 0 && char.IsHighSurrogate(text[length - 1])) length--;
            return Inspection.Ok(new { ok = true, action, available = true, output = text[..length], truncated });
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Inspection.Fail(action, "cli_timeout", available: true);
        }
        finally
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) { } // Exited between HasExited and Kill.
        }
    }

    private static async Task<(string, bool)> CaptureAsync(Stream source, CancellationToken ct)
    {
        var bytes = new byte[Inspection.OutputLimit + 1];
        var read = await source.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, ct);
        bool truncated = read > Inspection.OutputLimit;
        if (truncated)
            await source.CopyToAsync(Stream.Null, ct);
        return (Encoding.UTF8.GetString(bytes, 0, Math.Min(read, Inspection.OutputLimit)), truncated);
    }
}
