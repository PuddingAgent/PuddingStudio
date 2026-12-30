using System.IO;
using System.Runtime.InteropServices;
using OpenCvSharp;
using Pudding.Contracts.Computer;
using PuddingComputer.Connection;
using PuddingComputer.Windows;

namespace PuddingComputer.Worker;

internal static class ComputerWorkerProgram
{
    private static int _nativeResolverRegistered;

    [MTAThread]
    public static int Main(string[] args)
    {
        RegisterSharedOpenCvNativeResolver();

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

    /// <summary>
    /// When bundled under &lt;CoreDir&gt;/tools/computer-worker/, share OpenCvSharpExtern.dll
    /// from the parent Core directory instead of duplicating ~59 MB of native binaries.
    /// </summary>
    private static void RegisterSharedOpenCvNativeResolver()
    {
        if (Interlocked.Exchange(ref _nativeResolverRegistered, 1) != 0)
            return;

        NativeLibrary.SetDllImportResolver(typeof(Mat).Assembly, static (libraryName, assembly, searchPath) =>
        {
            if (NativeLibrary.TryLoad(libraryName, assembly, searchPath, out var defaultHandle))
                return defaultHandle;

            if (!libraryName.Contains("OpenCvSharpExtern", StringComparison.OrdinalIgnoreCase))
                return IntPtr.Zero;

            var fileName = libraryName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                ? libraryName
                : libraryName + ".dll";

            var baseDir = AppContext.BaseDirectory;
            var parentCoreDir = Path.GetFullPath(Path.Combine(baseDir, "..", ".."));
            string[] candidates =
            [
                Path.Combine(parentCoreDir, fileName),
                Path.Combine(parentCoreDir, "runtimes", "win-x64", "native", fileName),
            ];

            foreach (var candidate in candidates)
            {
                if (File.Exists(candidate) && NativeLibrary.TryLoad(candidate, out var sharedHandle))
                    return sharedHandle;
            }

            return IntPtr.Zero;
        });
    }
}
