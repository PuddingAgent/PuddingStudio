using System.Diagnostics;
using System.Text;

namespace PuddingPlatform.Services.Pipelines;

/// <summary>流水线本机进程的环境与资源限制。不能代替执行前授权或操作系统沙箱。</summary>
internal static class PipelineHostProcess
{
    internal const int MaxOutputChars = 64 * 1024;
    internal sealed record CapturedStream(string Text, bool Truncated);
    internal sealed record PipelineProcessResult(int ExitCode, CapturedStream Stdout, CapturedStream Stderr);

    internal static ProcessStartInfo Create(string executable, string directory)
    {
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.Environment.Clear();
        foreach (var name in new[] { "PATH", "SystemRoot", "TEMP", "TMP", "TMPDIR" })
            if (Environment.GetEnvironmentVariable(name) is { } value) start.Environment[name] = value;
        return start;
    }

    internal static async Task<PipelineProcessResult> RunAsync(ProcessStartInfo start, TimeSpan timeout, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        var token = deadline.Token;
        using var process = Process.Start(start) ?? throw new IOException("无法启动工作流进程。");
        try
        {
            process.StandardInput.Close();
            var stdout = DrainAsync(process.StandardOutput, token);
            var stderr = DrainAsync(process.StandardError, token);
            // 不能等待管道读取取消才杀进程。子进程可能持有写端，且没有任何输出。
            await Task.WhenAll(process.WaitForExitAsync(token), stdout, stderr).WaitAsync(token);
            return new(process.ExitCode, await stdout, await stderr);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && token.IsCancellationRequested)
        {
            throw new TimeoutException("工作流进程执行超时。");
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }

    // 按块读取，不按行分配。即使超限也持续排空两个管道，避免写满后阻塞。
    private static async Task<CapturedStream> DrainAsync(StreamReader reader, CancellationToken ct)
    {
        var buffer = new char[4096];
        var text = new StringBuilder();
        var truncated = false;
        while (true)
        {
            var count = await reader.ReadAsync(buffer.AsMemory(), ct);
            if (count == 0) break;
            var keep = Math.Min(count, MaxOutputChars - text.Length);
            text.Append(buffer, 0, keep);
            truncated |= count > keep;
        }
        return new(text.ToString().Trim(), truncated);
    }
}
