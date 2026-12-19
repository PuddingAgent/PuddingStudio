using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace PuddingCliQuota;

/// <summary>
/// 默认 agy 可执行文件定位器：优先检查已知安装目录（与 LocalCliDiscovery 对齐），再检索 PATH。
/// </summary>
public sealed class DefaultAgyExecutableLocator(
    IEnumerable<string>? searchPath = null,
    bool includeKnownLocations = true) : ICliExecutableLocator
{
    public string? FindExecutable(string toolOrDriver)
    {
        if (!CliQuotaService.IsAgyTool(toolOrDriver))
            return null;

        var fileName = OperatingSystem.IsWindows() ? "agy.exe" : "agy";
        var candidates = new List<string>();

        if (includeKnownLocations)
        {
            if (OperatingSystem.IsWindows())
            {
                var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (!string.IsNullOrWhiteSpace(localAppData))
                    candidates.Add(Path.Combine(localAppData, "agy", "bin", fileName));
            }

            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(userProfile))
                candidates.Add(Path.Combine(userProfile, ".local", "bin", fileName));
        }

        var pathDirs = searchPath
            ?? (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator);

        foreach (var rawDir in pathDirs)
        {
            var dir = rawDir.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(dir))
                continue;
            candidates.Add(Path.Combine(dir, fileName));
        }

        return candidates.FirstOrDefault(File.Exists);
    }
}

/// <summary>
/// 基于 <see cref="Process"/> 的 CLI 子进程执行器。
/// 异步并发读取 stdout/stderr 避免缓冲区死锁，超时或取消时强杀整个进程树防止孤儿进程。
/// </summary>
public sealed class ProcessCliUsageCommandRunner : ICliUsageCommandRunner
{
    public async Task<CliProcessResult> RunAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        ArgumentNullException.ThrowIfNull(arguments);
        ct.ThrowIfCancellationRequested();

        var startInfo = new ProcessStartInfo(executablePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(executablePath) ?? Environment.CurrentDirectory,
        };

        foreach (var arg in arguments)
            startInfo.ArgumentList.Add(arg);

        Process? process = null;
        try
        {
            process = Process.Start(startInfo);
            if (process is null)
            {
                return new CliProcessResult(
                    ExitCode: -1,
                    StandardOutput: string.Empty,
                    StandardError: string.Empty,
                    TimedOut: false,
                    LaunchError: "未能启动子进程。");
            }
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            return new CliProcessResult(
                ExitCode: -1,
                StandardOutput: string.Empty,
                StandardError: string.Empty,
                TimedOut: false,
                LaunchError: ex.Message);
        }

        using (process)
        using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timeoutCts.CancelAfter(timeout);
            try
            {
                process.StandardInput.Close();
                var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
                var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                var outputs = await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);

                return new CliProcessResult(
                    ExitCode: process.ExitCode,
                    StandardOutput: outputs[0],
                    StandardError: outputs[1],
                    TimedOut: false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                TryKillProcessTree(process);
                return new CliProcessResult(
                    ExitCode: -1,
                    StandardOutput: string.Empty,
                    StandardError: string.Empty,
                    TimedOut: true);
            }
            catch (OperationCanceledException)
            {
                TryKillProcessTree(process);
                throw;
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                TryKillProcessTree(process);
                return new CliProcessResult(
                    ExitCode: -1,
                    StandardOutput: string.Empty,
                    StandardError: string.Empty,
                    TimedOut: false,
                    LaunchError: ex.Message);
            }
        }
    }

    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Best-effort cleanup when process already exited or access denied.
        }
    }
}
