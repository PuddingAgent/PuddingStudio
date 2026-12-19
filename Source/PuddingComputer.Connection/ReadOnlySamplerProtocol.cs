using System.Diagnostics;

namespace PuddingComputer.Connection;

/// <summary>
/// Wire messages for the window-authorized standalone read-only sampler worker mode (§5, M4-2).
/// <para>
/// Structural invariants:
/// - Transport is private redirected stdin/stdout (no window handle, identity, or grant in argv).
/// - Replies carry ONLY a transient downsampled luma thumbnail and observed <see cref="WindowStamp"/>:
///   NO snapshot IDs, NO control rows, NO visual click maps, NO grants, and NO write actions.
/// - Never invokes <see cref="ComputerWindowSession.ObserveAsync"/> or refreshes active authorization.
/// </para>
/// </summary>
public sealed record ReadOnlySamplerStart(
    WindowStamp ApprovedWindow,
    DateTimeOffset ExpiresUtc,
    int ThumbWidth = 32,
    int ThumbHeight = 18);

public sealed record ReadOnlySamplerCommand(string Kind, long SequenceId)
{
    public const string SampleKind = "sample";
    public const string StopKind = "stop";
}

public sealed record ReadOnlySamplerReply(
    bool Ok,
    long SequenceId,
    WindowStamp? ObservedWindow = null,
    int Width = 0,
    int Height = 0,
    byte[]? LumaPixels = null,
    string? Error = null);

public static class ReadOnlySamplerProtocol
{
    public const string WorkerModeArg = "--readonly-sampler";
    public const int MinThumbDimension = 4;
    public const int MaxThumbDimension = 128;
    public const int RequestLimit = 16 * 1024;
    public const int ReplyLimit = 64 * 1024;
    public const int SampleTimeoutSeconds = 6;
    public const int MaxProcessLifetimeSeconds = 190;
}

/// <summary>
/// Read-only sampling channel bound to a single authorized window.
/// Never issues control credentials, never refreshes authorization, and stops on first error.
/// </summary>
public interface IReadOnlySamplerChannel : IAsyncDisposable
{
    Task<ReadOnlySamplerReply> SampleAsync(long sequenceId, CancellationToken ct);
    Task StopAsync(CancellationToken ct = default);
}

/// <summary>
/// Persistent window-authorized read-only sampler process adapter (M4-2).
/// Spawns <c>PuddingComputer.Worker.exe --readonly-sampler</c> at most once per authorized window session
/// instead of spawning a new Worker process on every observation tick, and terminates immediately on any error.
/// </summary>
public sealed class ReadOnlyWindowSamplerProcess : IReadOnlySamplerChannel
{
    private readonly ReadOnlySamplerStart _start;
    private readonly string _workerPath;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private Process? _process;
    private Task? _stderrDrain;
    private bool _stopped;
    private string? _stopError;

    public ReadOnlyWindowSamplerProcess(
        ReadOnlySamplerStart start,
        string? workerExecutablePath = null)
    {
        _start = start ?? throw new ArgumentNullException(nameof(start));
        _workerPath = string.IsNullOrWhiteSpace(workerExecutablePath)
            ? Path.Combine(AppContext.BaseDirectory, "tools", "computer-worker", "PuddingComputer.Worker.exe")
            : workerExecutablePath;
    }

    public bool IsStopped => _stopped;
    public int ProcessLaunchCount { get; private set; }

    public async Task<ReadOnlySamplerReply> SampleAsync(long sequenceId, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_stopped)
                return new ReadOnlySamplerReply(false, sequenceId, Error: _stopError ?? "sampler_stopped");

            if (!OperatingSystem.IsWindows() || !File.Exists(_workerPath))
                return StopAndFail(sequenceId, "worker_unavailable");

            if (_start.ApprovedWindow.Handle <= 0 || _start.ApprovedWindow.Pid <= 0)
                return StopAndFail(sequenceId, "window_unavailable");

            if (DateTimeOffset.UtcNow >= _start.ExpiresUtc)
                return StopAndFail(sequenceId, "permission_expired");

            if (_process is null)
            {
                if (!await TryLaunchAndInitializeAsync(ct))
                    return new ReadOnlySamplerReply(false, sequenceId, Error: _stopError ?? "worker_start_failed");
            }

            if (_process is null || _process.HasExited)
                return StopAndFail(sequenceId, "sampler_process_exited");

            using var sampleBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            sampleBudget.CancelAfter(TimeSpan.FromSeconds(ReadOnlySamplerProtocol.SampleTimeoutSeconds));
            var stepCt = sampleBudget.Token;

            try
            {
                await WindowProtocol.WriteAsync(
                    _process.StandardInput.BaseStream,
                    new ReadOnlySamplerCommand(ReadOnlySamplerCommand.SampleKind, sequenceId),
                    ReadOnlySamplerProtocol.RequestLimit,
                    stepCt);

                var reply = await WindowProtocol.ReadAsync<ReadOnlySamplerReply>(
                    _process.StandardOutput.BaseStream,
                    ReadOnlySamplerProtocol.ReplyLimit,
                    stepCt);

                if (!reply.Ok)
                {
                    TerminateProcess(reply.Error ?? "capture_failed");
                    return reply;
                }

                return reply;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                TerminateProcess("cancelled");
                throw;
            }
            catch (OperationCanceledException)
            {
                return StopAndFail(sequenceId, "sampler_timeout");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return StopAndFail(sequenceId, $"sampler_ipc_failed:{ex.GetType().Name}");
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_process is not null && !_process.HasExited)
            {
                try
                {
                    using var stopCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                    await WindowProtocol.WriteAsync(
                        _process.StandardInput.BaseStream,
                        new ReadOnlySamplerCommand(ReadOnlySamplerCommand.StopKind, 0),
                        ReadOnlySamplerProtocol.RequestLimit,
                        stopCts.Token);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // Fall through to process termination.
                }
            }

            TerminateProcess("stopped");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await StopAsync(CancellationToken.None);
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            _gate.Dispose();
        }
    }

    private async Task<bool> TryLaunchAndInitializeAsync(CancellationToken ct)
    {
        var process = new Process
        {
            StartInfo = new ProcessStartInfo(_workerPath)
            {
                WorkingDirectory = Path.GetDirectoryName(_workerPath)!,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            }
        };
        process.StartInfo.ArgumentList.Add(ReadOnlySamplerProtocol.WorkerModeArg);

        if (!process.Start())
        {
            process.Dispose();
            _stopped = true;
            _stopError = "worker_start_failed";
            return false;
        }

        ProcessLaunchCount++;
        _process = process;
        _stderrDrain = process.StandardError.BaseStream.CopyToAsync(Stream.Null, CancellationToken.None);

        using var initBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        initBudget.CancelAfter(TimeSpan.FromSeconds(ReadOnlySamplerProtocol.SampleTimeoutSeconds));
        try
        {
            await WindowProtocol.WriteAsync(
                process.StandardInput.BaseStream,
                _start,
                ReadOnlySamplerProtocol.RequestLimit,
                initBudget.Token);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            TerminateProcess($"sampler_init_failed:{ex.GetType().Name}");
            return false;
        }
    }

    private ReadOnlySamplerReply StopAndFail(long sequenceId, string error)
    {
        TerminateProcess(error);
        return new ReadOnlySamplerReply(false, sequenceId, Error: error);
    }

    private void TerminateProcess(string error)
    {
        _stopped = true;
        _stopError ??= error;

        var proc = _process;
        _process = null;
        if (proc is null)
            return;

        try
        {
            if (!proc.HasExited)
                proc.Kill();
        }
        catch (InvalidOperationException) when (proc.HasExited)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
        }
        finally
        {
            proc.Dispose();
            _ = _stderrDrain;
            _stderrDrain = null;
        }
    }
}
