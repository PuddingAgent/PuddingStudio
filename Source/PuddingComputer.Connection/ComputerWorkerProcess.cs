using System.Diagnostics;
using Pudding.Contracts.Computer;

namespace PuddingComputer.Connection;

/// <summary>One request per process. Cancellation retires the whole UIA apartment, never replaying input.</summary>
public sealed class ComputerWorkerProcess : IComputerWorker
{
    public async Task<WorkerReply> SendAsync(WorkerRequest request, CancellationToken cancellation)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "tools", "computer-worker", "PuddingComputer.Worker.exe");
        if (!OperatingSystem.IsWindows() || !File.Exists(path)) return WorkerReply.Block("worker_unavailable");
        cancellation.ThrowIfCancellationRequested();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        budget.CancelAfter(TimeSpan.FromSeconds(request.Approved == null
            ? WindowProtocol.FirstRequestSeconds : WindowProtocol.OperationSeconds));
        var ct = budget.Token;
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(path)
            {
                WorkingDirectory = Path.GetDirectoryName(path)!,
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
            }
        };
        if (!process.Start()) return WorkerReply.Block("worker_start_failed");
        try
        {
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, ct);
            await WindowProtocol.WriteAsync(process.StandardInput.BaseStream, request, WindowProtocol.RequestLimit, ct);
            var reply = await WindowProtocol.ReadAsync<WorkerReply>(process.StandardOutput.BaseStream, WindowProtocol.ReplyLimit, ct);
            await process.WaitForExitAsync(ct);
            await errors;
            if (process.ExitCode != 0) throw new IOException("Computer worker failed.");
            return reply;
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(); }
                catch (InvalidOperationException) when (process.HasExited) { }
            }
        }
    }
}
