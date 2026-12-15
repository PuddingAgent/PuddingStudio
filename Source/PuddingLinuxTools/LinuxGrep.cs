using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace PuddingLinuxTools;

/// <summary>Accept only files admitted by the caller. Null means the managed scan must handle the batch.</summary>
public interface ILiteralFileFilter
{
    Task<IReadOnlySet<string>?> FindCandidatesAsync(
        IReadOnlyList<string> files, string query, bool caseSensitive, CancellationToken cancellationToken);
}

/// <summary>One GNU grep process per bounded batch. Neither shell syntax nor recursion is accepted.</summary>
public sealed class LinuxGrep : ILiteralFileFilter
{
    public async Task<IReadOnlySet<string>?> FindCandidatesAsync(
        IReadOnlyList<string> files, string query, bool caseSensitive, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsLinux() || files.Count == 0 || files.Count > 2000 ||
            string.IsNullOrEmpty(query) || query.Length > 4096 || query.IndexOfAny(['\0', '\r', '\n', '\uFFFD']) >= 0 ||
            (!caseSensitive && !System.Text.Ascii.IsValid(query))) return null;

        var start = new ProcessStartInfo("/usr/bin/grep")
        {
            UseShellExecute = false, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false, true)
        };
        start.Environment.Clear();
        start.Environment["LC_ALL"] = "C";
        foreach (var arg in new[] { "-F", "-l", "-Z", "-a", "--devices=skip", "--directories=skip" })
            start.ArgumentList.Add(arg);
        if (!caseSensitive) start.ArgumentList.Add("-i");
        // Read the literal from stdin so process listings contain no query text.
        start.ArgumentList.Add("-f");
        start.ArgumentList.Add("-");
        start.ArgumentList.Add("--");
        var bytes = 0;
        foreach (var path in files)
        {
            if (!Path.IsPathFullyQualified(path) || path.Contains('\0')) return null;
            bytes += Encoding.UTF8.GetByteCount(path) + 1;
            if (bytes > 512 * 1024) return null;
            start.ArgumentList.Add(path);
        }

        using var process = new Process { StartInfo = start };
        try
        {
            if (!process.Start()) return null;
            using var registration = cancellationToken.Register(() =>
            {
                try { process.Kill(); }
                catch (Exception e) when (e is InvalidOperationException or Win32Exception) { }
            });
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
            await process.StandardInput.BaseStream.WriteAsync(Encoding.UTF8.GetBytes(query + "\n"), cancellationToken);
            process.StandardInput.Close();
            await process.WaitForExitAsync(CancellationToken.None);
            await errors;
            var result = await output;
            cancellationToken.ThrowIfCancellationRequested();
            if (process.ExitCode is not (0 or 1) || (result.Length != 0 && result[^1] != '\0') ||
                (process.ExitCode == 1) != (result.Length == 0)) return null;
            return result.Split('\0', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or DecoderFallbackException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
    }
}
