using System.IO;
using Pudding.Contracts.Computer;
using PuddingComputer.Connection;
using PuddingComputer.Windows;

namespace PuddingComputer.Worker;

internal static class ComputerWorkerProgram
{
    [MTAThread]
    public static int Main(string[] args)
    {
        if (args.Length == 1 && string.Equals(args[0], ReadOnlySamplerProtocol.WorkerModeArg, StringComparison.Ordinal))
            return ReadOnlySamplerLoop.RunProcessMain();

        if (!Console.IsInputRedirected || !Console.IsOutputRedirected) return 2;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(WindowProtocol.WatchdogSeconds));
        using var watchdog = timeout.Token.Register(() => Environment.Exit(3));
        var input = Console.OpenStandardInput();
        var request = WindowProtocol.ReadAsync<WorkerRequest>(input, WindowProtocol.RequestLimit, timeout.Token)
            .GetAwaiter().GetResult();
        // The other end remains open until the caller has received the result. Never outlive an abandoned command.
        var watcher = new Thread(() =>
        {
            try { input.ReadByte(); }
            catch (IOException) { /* Parent closed the pipe. */ }
            Environment.Exit(4);
        }) { IsBackground = true };
        watcher.Start();
        WindowsDpiEnforcer.Declare();
        WorkerReply result;
        try
        {
            using var gate = DesktopDispatchLock.TryEnter();
            result = gate is null ? WorkerReply.Block("desktop_busy") : new WindowDriver().Execute(request, timeout.Token);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            result = request.Action is null ? WorkerReply.Block("window_unavailable")
                : new(ComputerCompletion.Unknown, "dispatch_uncertain");
        }
        WindowProtocol.WriteAsync(Console.OpenStandardOutput(), result, WindowProtocol.ReplyLimit, timeout.Token)
            .GetAwaiter().GetResult();
        return 0;
    }
}
