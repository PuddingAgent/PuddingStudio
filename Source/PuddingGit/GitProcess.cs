using System.ComponentModel;
using System.Diagnostics;
using System.Text;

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
    internal async Task<GitOutput> RunAsync(CancellationToken ct, params string[] args)
    {
        if (limits.Timeout <= TimeSpan.Zero || limits.Timeout > TimeSpan.FromMinutes(1) ||
            limits.MaxBytes is < 256 or > 16 * 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(limits));
        ct.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(limits.Timeout);
        var info = new ProcessStartInfo("git")
        {
            WorkingDirectory = root, CreateNoWindow = true, UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true
        };
        foreach (string key in info.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
            info.Environment.Remove(key);
        info.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        info.Environment["GIT_CONFIG_GLOBAL"] = "/dev/null";
        info.Environment["GIT_TERMINAL_PROMPT"] = "0";
        info.Environment["GIT_NO_LAZY_FETCH"] = "1";
        info.Environment["LC_ALL"] = "C";
        foreach (var arg in new[] {
            "--no-pager", "--no-optional-locks", "--no-replace-objects", "--literal-pathspecs",
            "-c", "core.hooksPath=/dev/null", "-c", "core.fsmonitor=false",
            "-c", "protocol.allow=never", "-c", "core.quotePath=false", "-c", "color.ui=false",
            "-c", "log.showSignature=false", "-c", "submodule.recurse=false"
        }) info.ArgumentList.Add(arg);
        foreach (var arg in args) info.ArgumentList.Add(arg);

        using var process = new Process { StartInfo = info };
        try { process.Start(); }
        catch (Win32Exception) { throw new GitReadException("git_unavailable"); }

        void Stop()
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { } // Already exited.
        }
        async Task<byte[]> ReadAsync(Stream stream, int max, bool keep)
        {
            var buffer = new byte[8192];
            using var result = new MemoryStream();
            int count;
            while ((count = await stream.ReadAsync(buffer, deadline.Token)) != 0)
            {
                if (keep) result.Write(buffer, 0, Math.Min(count, max + 1));
                if (count > max) { Stop(); break; }
                max -= count;
            }
            return result.ToArray();
        }

        try
        {
            process.StandardInput.Close();
            using var cancel = deadline.Token.Register(Stop);
            var output = ReadAsync(process.StandardOutput.BaseStream, limits.MaxBytes, true);
            await Task.WhenAll(output, ReadAsync(process.StandardError.BaseStream, 65536, false),
                process.WaitForExitAsync(deadline.Token));
            deadline.Token.ThrowIfCancellationRequested();
            var bytes = await output;
            bool truncated = bytes.Length > limits.MaxBytes;
            return new(process.ExitCode, Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, limits.MaxBytes)), truncated);
        }
        catch (Exception ex) when (deadline.IsCancellationRequested && ex is OperationCanceledException or IOException)
        {
            ct.ThrowIfCancellationRequested();
            throw new GitReadException("git_timeout");
        }
        finally { Stop(); }
    }
}
