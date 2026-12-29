using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace PuddingGit;

// Internal only. Each adapter builds its own closed set of commands. Never retain stderr.
internal static class RestrictedProcess
{
    internal static async Task<GitOutput> RunAsync(string tool, string root, GitReadLimits limits,
        Action<ProcessStartInfo> configure, CancellationToken ct, string? stdin = null)
    {
        if (limits.Timeout <= TimeSpan.Zero || limits.Timeout > TimeSpan.FromMinutes(1) ||
            limits.MaxBytes is < 256 or > 16 * 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(limits));
        ct.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(limits.Timeout);
        var info = new ProcessStartInfo(tool)
        {
            WorkingDirectory = root, CreateNoWindow = true, UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true
        };
        configure(info);

        using var process = new Process { StartInfo = info };
        try { process.Start(); }
        catch (Win32Exception) { throw new GitReadException(tool + "_unavailable"); }

        void Stop()
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { } // Already exited.
        }
        bool stderrOverflow = false;
        async Task<byte[]> ReadAsync(Stream stream, int max, bool keep)
        {
            var buffer = new byte[8192];
            using var result = new MemoryStream();
            int count;
            while ((count = await stream.ReadAsync(buffer, deadline.Token)) != 0)
            {
                if (keep) result.Write(buffer, 0, Math.Min(count, max + 1));
                if (count > max) { if (!keep) stderrOverflow = true; Stop(); break; }
                max -= count;
            }
            return result.ToArray();
        }

        async Task SendAsync()
        {
            using var input = process.StandardInput.BaseStream;
            if (stdin != null) await input.WriteAsync(Encoding.UTF8.GetBytes(stdin), deadline.Token);
        }

        try
        {
            using var cancel = deadline.Token.Register(Stop);
            var output = ReadAsync(process.StandardOutput.BaseStream, limits.MaxBytes, true);
            await Task.WhenAll(output, ReadAsync(process.StandardError.BaseStream, 65536, false), SendAsync(),
                process.WaitForExitAsync(deadline.Token));
            deadline.Token.ThrowIfCancellationRequested();
            if (stderrOverflow) throw new GitReadException(tool + "_read_failed");
            var bytes = await output;
            bool truncated = bytes.Length > limits.MaxBytes;
            int length = Math.Min(bytes.Length, limits.MaxBytes);
            // Avoid replacing a partial final code point with three bytes past the cap.
            if (truncated)
                while (length > 0 && (bytes[length] & 0xC0) == 0x80) length--;
            return new(process.ExitCode, Encoding.UTF8.GetString(bytes, 0, length), truncated);
        }
        catch (Exception ex) when (deadline.IsCancellationRequested && ex is OperationCanceledException or IOException)
        {
            ct.ThrowIfCancellationRequested();
            throw new GitReadException(tool + "_timeout");
        }
        finally
        {
            Stop();
            if (!process.HasExited)
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        }
    }
}
