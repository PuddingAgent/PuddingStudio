using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenCvSharp;
using Pudding.Contracts.Computer;
using PuddingComputer.Connection;
using PuddingComputer.Worker;

namespace PuddingComputer.WorkerTests;

/// <summary>
/// M4-2 口径先行量化与 Worker 独立只读采样回路验证（§5 后续再评估连续观察 / §6 M4 / §7）：
/// 在同一单调时钟（<see cref="Stopwatch.GetTimestamp"/>）下对比「每次拉起一个 Worker 进程」与
/// 「按窗口授权的常驻只读采样器（OS 匿名管道 IPC + 720p BGRA32→32×18 灰度降采样）」的合成观察延迟与成本差；
/// 真机活窗 WGC 帧抓取、真机 FlaUI 枚举与云端推理按 §7 标为「待测」。
/// </summary>
[TestClass]
[TestCategory("Component.PuddingComputer.Worker")]
public sealed class ReadOnlySamplerQuantificationTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task QuantifyPerRequestWorker_Vs_PersistentReadOnlySampler_MonotonicClock()
    {
        // Coverlet adds counters to every pixel in the test host's Worker copy.
        // Time both paths against the same Worker build. Functional tests keep the instrumented copy.
        var path = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "SamplerWorker.path")).Trim();
        var workerDll = Path.GetFullPath(path, AppContext.BaseDirectory);
        var context = new AssemblyLoadContext("SamplerTiming", isCollectible: true);
        try
        {
            context.LoadFromAssemblyPath(workerDll);
            var fixture = typeof(ReadOnlySamplerQuantificationTests);
            var isolated = context.LoadFromAssemblyPath(fixture.Assembly.Location).GetType(fixture.FullName!, throwOnError: true)!;
            var measure = isolated.GetMethod(nameof(MeasureSamplerAsync), BindingFlags.Static | BindingFlags.NonPublic)!
                .CreateDelegate<Func<string, TestContext, Task>>();
            await measure(Path.ChangeExtension(workerDll, ".exe"), TestContext);
        }
        finally
        {
            context.Unload();
        }
    }

    private static async Task MeasureSamplerAsync(string workerExe, TestContext testContext)
    {
        Assert.IsTrue(File.Exists(workerExe), $"Expected worker executable at {workerExe}");

        // 1. Baseline: per-request one-shot Worker process launch + IPC + 1280x720 PNG encode + WindowVisual.Analyze.
        var oneShotColdMs = await MeasureOneShotWorkerAsync(workerExe, CancellationToken.None);
        var oneShotWarmSamples = new double[10];
        for (var i = 0; i < oneShotWarmSamples.Length; i++)
            oneShotWarmSamples[i] = await MeasureOneShotWorkerAsync(workerExe, CancellationToken.None);

        using var mat720 = BuildSyntheticUiMat(1280, 720);
        var rect720 = new PhysicalRect(0, 0, 1280, 720);
        var warmPng = mat720.ToBytes(".png");
        _ = WindowVisual.Analyze(warmPng, rect720, rect720);

        byte[] png720 = warmPng;
        var pngEncodeSamples = MeasureSyncSamples(10, () => png720 = mat720.ToBytes(".png"));
        var visualAnalyzeSamples = MeasureSyncSamples(10, () => _ = WindowVisual.Analyze(png720, rect720, rect720));

        // 2. Experiment: one-time --readonly-sampler Worker process launch (handle=0 fail-closed) +
        //    persistent OS AnonymousPipe IPC + 1280x720 BGRA32 -> 32x18 luma downsample (no PNG, no WindowVisual.Analyze).
        var samplerStartColdMs = await MeasureSamplerProcessFailClosedStartAsync(workerExe, CancellationToken.None);
        var samplerStartWarmSamples = new double[5];
        for (var i = 0; i < samplerStartWarmSamples.Length; i++)
            samplerStartWarmSamples[i] = await MeasureSamplerProcessFailClosedStartAsync(workerExe, CancellationToken.None);

        var bgra720 = BuildSyntheticBgra32(1280, 720);
        _ = ReadOnlySamplerLoop.DownsampleBgra32ToLuma(bgra720, 1280, 720, 32, 18); // JIT warmup
        var downsampleSamples = MeasureSyncSamples(30, () =>
        {
            var luma = ReadOnlySamplerLoop.DownsampleBgra32ToLuma(bgra720, 1280, 720, 32, 18);
            Assert.HasCount(32 * 18, luma);
        });

        var stamp = new WindowStamp(0x2001, 4242, 638000000000000000L, 99, rect720, 96);
        var backend = new SyntheticReadOnlyBackend(stamp, bgra720, 1280, 720);
        var clock = new SamplerQuantTestClock(new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero));
        var persistentTickSamples = await MeasurePersistentPipeSamplerTicksAsync(stamp, backend, clock, tickCount: 30);

        var oneShotWarmP50 = Percentile(oneShotWarmSamples, 50);
        var pngEncodeP50 = Percentile(pngEncodeSamples, 50);
        var visualAnalyzeP50 = Percentile(visualAnalyzeSamples, 50);
        var perRequestVisualP50 = oneShotWarmP50 + pngEncodeP50 + visualAnalyzeP50;

        var samplerLaunchWarmP50 = Percentile(samplerStartWarmSamples, 50);
        var downsampleP50 = Percentile(downsampleSamples, 50);
        var persistentTickP50 = Percentile(persistentTickSamples, 50);
        var persistentTickP95 = Percentile(persistentTickSamples, 95);
        var persistentTickMean = persistentTickSamples.Average();
        var perTickSpeedup = perRequestVisualP50 / Math.Max(0.001, persistentTickP50);
        var breakEvenTicks = samplerLaunchWarmP50 / Math.Max(0.001, perRequestVisualP50 - persistentTickP50);

        testContext.WriteLine("[M4-2 Monotonic Clock Quantification: Per-Request Worker vs Persistent Read-Only Sampler]");
        testContext.WriteLine($"  Per-Request Worker Spawn+IPC (cold n=1):          {oneShotColdMs:F2} ms");
        testContext.WriteLine($"  Per-Request Worker Spawn+IPC (warm n=10):         P50={oneShotWarmP50:F2} ms, P95={Percentile(oneShotWarmSamples, 95):F2} ms, Mean={oneShotWarmSamples.Average():F2} ms");
        testContext.WriteLine($"  Per-Request PNG Encode (720p, n=10):              P50={pngEncodeP50:F2} ms ({png720.Length} bytes)");
        testContext.WriteLine($"  Per-Request WindowVisual.Analyze (720p, n=10):    P50={visualAnalyzeP50:F2} ms");
        testContext.WriteLine($"  Per-Request Visual Snapshot Est. Total (P50):     {perRequestVisualP50:F2} ms (excl. live WGC/FlaUI = 待测)");
        testContext.WriteLine($"  Read-Only Sampler One-Time Spawn (cold/warm P50): {samplerStartColdMs:F2} ms / {samplerLaunchWarmP50:F2} ms");
        testContext.WriteLine($"  Read-Only Sampler BGRA32->32x18 Luma (n=30):      P50={downsampleP50:F3} ms, P95={Percentile(downsampleSamples, 95):F3} ms (576 bytes, no PNG)");
        testContext.WriteLine($"  Read-Only Sampler Persistent Pipe+Downsample(30): P50={persistentTickP50:F3} ms, P95={persistentTickP95:F3} ms, Mean={persistentTickMean:F3} ms (excl. live WGC = 待测)");
        testContext.WriteLine($"  Per-Tick Synthetic Reduction:                     {(1.0 - (persistentTickP50 / perRequestVisualP50)):P2} ({perTickSpeedup:F1}x faster per tick; break-even ~= {breakEvenTicks:F2} ticks)");

        Assert.IsLessThan(oneShotWarmP50, persistentTickP50, "Persistent read-only sampler tick must be strictly faster than spawning a Worker process per observation.");
        Assert.IsLessThan(perRequestVisualP50 * 0.1, persistentTickP50, "Persistent read-only sampler tick should cut synthetic per-tick overhead by >90%.");
    }

    [TestMethod]
    public async Task ReadOnlySamplerLoop_FailClosed_OnHandleZero_Expiry_CrossWindow_Lock_AndException()
    {
        // 1. Real worker process with --readonly-sampler must fail closed on handle=0 and exit cleanly.
        var workerExe = Path.Combine(AppContext.BaseDirectory, "PuddingComputer.Worker.exe");
        var reply0 = await RunSamplerProcessOnceAsync(
            workerExe,
            new ReadOnlySamplerStart(new WindowStamp(0, 0, 0, 0, default, 96), DateTimeOffset.UtcNow.AddMinutes(1)),
            CancellationToken.None);
        Assert.IsFalse(reply0.Ok);
        Assert.AreEqual("window_unavailable", reply0.Error);

        var rect = new PhysicalRect(0, 0, 128, 72);
        var stamp = new WindowStamp(0x3001, 4242, 638000000000000000L, 12, rect, 96);
        var bgra = BuildSyntheticBgra32(128, 72);
        var startUtc = new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

        // 2. Grant expiry -> permission_expired and loop exits immediately (never refreshes grant).
        {
            var clock = new SamplerQuantTestClock(startUtc);
            var backend = new SyntheticReadOnlyBackend(stamp, bgra, 128, 72);
            var replies = await RunLoopScenarioAsync(
                new ReadOnlySamplerStart(stamp, startUtc.AddSeconds(10), 16, 9),
                backend,
                clock,
                async send =>
                {
                    var r1 = await send(1);
                    Assert.IsTrue(r1.Ok);
                    Assert.HasCount(16 * 9, r1.LumaPixels!);
                    clock.Now = startUtc.AddSeconds(10); // expired!
                    var r2 = await send(2);
                    return [r1, r2];
                });

            Assert.IsFalse(replies[1].Ok);
            Assert.AreEqual("permission_expired", replies[1].Error);
            Assert.AreEqual(1, backend.CaptureCalls);
        }

        // 3. Window replaced / cross-window -> window_changed with ObservedWindow and loop exits immediately.
        {
            var clock = new SamplerQuantTestClock(startUtc);
            var backend = new SyntheticReadOnlyBackend(stamp, bgra, 128, 72);
            var foreignStamp = stamp with { Pid = 9999 };
            var replies = await RunLoopScenarioAsync(
                new ReadOnlySamplerStart(stamp, startUtc.AddMinutes(3), 16, 9),
                backend,
                clock,
                async send =>
                {
                    var r1 = await send(1);
                    Assert.IsTrue(r1.Ok);
                    backend.CurrentStamp = foreignStamp;
                    var r2 = await send(2);
                    return [r1, r2];
                });

            Assert.IsFalse(replies[1].Ok);
            Assert.AreEqual("window_changed", replies[1].Error);
            Assert.AreEqual(9999, replies[1].ObservedWindow?.Pid);
            Assert.AreEqual(1, backend.CaptureCalls);
        }

        // 4. Screen locked -> screen_locked and loop exits immediately.
        {
            var clock = new SamplerQuantTestClock(startUtc);
            var backend = new SyntheticReadOnlyBackend(stamp, bgra, 128, 72) { DesktopBlockReason = "screen_locked" };
            var replies = await RunLoopScenarioAsync(
                new ReadOnlySamplerStart(stamp, startUtc.AddMinutes(3), 16, 9),
                backend,
                clock,
                async send => [await send(1)]);

            Assert.IsFalse(replies[0].Ok);
            Assert.AreEqual("screen_locked", replies[0].Error);
            Assert.AreEqual(0, backend.CaptureCalls);
        }

        // 5. Capture exception -> capture_failed and loop exits immediately (异常停止).
        {
            var clock = new SamplerQuantTestClock(startUtc);
            var backend = new SyntheticReadOnlyBackend(stamp, bgra, 128, 72) { ThrowOnCapture = new InvalidOperationException("WGC_DEVICE_LOST") };
            var replies = await RunLoopScenarioAsync(
                new ReadOnlySamplerStart(stamp, startUtc.AddMinutes(3), 16, 9),
                backend,
                clock,
                async send => [await send(1)]);

            Assert.IsFalse(replies[0].Ok);
            Assert.AreEqual("capture_failed", replies[0].Error);
            Assert.AreEqual(1, backend.CaptureCalls);
        }
    }

    private static async Task<double[]> MeasurePersistentPipeSamplerTicksAsync(
        WindowStamp stamp,
        SyntheticReadOnlyBackend backend,
        SamplerQuantTestClock clock,
        int tickCount)
    {
        using var c2s = new AnonymousPipeServerStream(PipeDirection.Out);
        using var s2c = new AnonymousPipeServerStream(PipeDirection.In);
        using var workerIn = new AnonymousPipeClientStream(PipeDirection.In, c2s.ClientSafePipeHandle);
        using var workerOut = new AnonymousPipeClientStream(PipeDirection.Out, s2c.ClientSafePipeHandle);

        var loopTask = Task.Run(() => ReadOnlySamplerLoop.RunAsync(workerIn, workerOut, backend, clock, CancellationToken.None));
        try
        {
            await WindowProtocol.WriteAsync(
                c2s,
                new ReadOnlySamplerStart(stamp, clock.Now.AddMinutes(3), 32, 18),
                ReadOnlySamplerProtocol.RequestLimit,
                CancellationToken.None);

            // Warmup tick
            await WindowProtocol.WriteAsync(c2s, new ReadOnlySamplerCommand(ReadOnlySamplerCommand.SampleKind, 0), ReadOnlySamplerProtocol.RequestLimit, CancellationToken.None);
            var warm = await WindowProtocol.ReadAsync<ReadOnlySamplerReply>(s2c, ReadOnlySamplerProtocol.ReplyLimit, CancellationToken.None);
            Assert.IsTrue(warm.Ok);

            var samples = new double[tickCount];
            for (var i = 0; i < tickCount; i++)
            {
                var t0 = Stopwatch.GetTimestamp();
                await WindowProtocol.WriteAsync(c2s, new ReadOnlySamplerCommand(ReadOnlySamplerCommand.SampleKind, i + 1), ReadOnlySamplerProtocol.RequestLimit, CancellationToken.None);
                var reply = await WindowProtocol.ReadAsync<ReadOnlySamplerReply>(s2c, ReadOnlySamplerProtocol.ReplyLimit, CancellationToken.None);
                samples[i] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                Assert.IsTrue(reply.Ok);
                Assert.HasCount(32 * 18, reply.LumaPixels!);
            }

            await WindowProtocol.WriteAsync(c2s, new ReadOnlySamplerCommand(ReadOnlySamplerCommand.StopKind, 0), ReadOnlySamplerProtocol.RequestLimit, CancellationToken.None);
            var exitCode = await loopTask;
            Assert.AreEqual(0, exitCode);
            return samples;
        }
        finally
        {
            c2s.Dispose();
            await loopTask;
        }
    }

    private static async Task<ReadOnlySamplerReply[]> RunLoopScenarioAsync(
        ReadOnlySamplerStart start,
        IReadOnlyWindowSamplerBackend backend,
        TimeProvider clock,
        Func<Func<long, Task<ReadOnlySamplerReply>>, Task<ReadOnlySamplerReply[]>> run)
    {
        using var c2s = new AnonymousPipeServerStream(PipeDirection.Out);
        using var s2c = new AnonymousPipeServerStream(PipeDirection.In);
        using var workerIn = new AnonymousPipeClientStream(PipeDirection.In, c2s.ClientSafePipeHandle);
        using var workerOut = new AnonymousPipeClientStream(PipeDirection.Out, s2c.ClientSafePipeHandle);

        var loopTask = Task.Run(() => ReadOnlySamplerLoop.RunAsync(workerIn, workerOut, backend, clock, CancellationToken.None));
        await WindowProtocol.WriteAsync(c2s, start, ReadOnlySamplerProtocol.RequestLimit, CancellationToken.None);

        async Task<ReadOnlySamplerReply> SendSampleAsync(long seq)
        {
            await WindowProtocol.WriteAsync(c2s, new ReadOnlySamplerCommand(ReadOnlySamplerCommand.SampleKind, seq), ReadOnlySamplerProtocol.RequestLimit, CancellationToken.None);
            return await WindowProtocol.ReadAsync<ReadOnlySamplerReply>(s2c, ReadOnlySamplerProtocol.ReplyLimit, CancellationToken.None);
        }

        var replies = await run(SendSampleAsync);
        c2s.Dispose();
        var exitCode = await loopTask;
        Assert.AreEqual(0, exitCode);
        return replies;
    }

    private static async Task<double> MeasureOneShotWorkerAsync(string workerExe, CancellationToken ct)
    {
        var t0 = Stopwatch.GetTimestamp();
        using var process = StartWorkerProcess(workerExe, extraArg: null);
        try
        {
            var stderrDrain = process.StandardError.BaseStream.CopyToAsync(Stream.Null, ct);
            await WindowProtocol.WriteAsync(
                process.StandardInput.BaseStream,
                new WorkerRequest(0, ComputerScope.ReadTree, null),
                WindowProtocol.RequestLimit,
                ct);
            var reply = await WindowProtocol.ReadAsync<WorkerReply>(
                process.StandardOutput.BaseStream,
                WindowProtocol.ReplyLimit,
                ct);
            await process.WaitForExitAsync(ct);
            await stderrDrain;
            Assert.AreEqual(0, process.ExitCode);
            Assert.AreEqual("window_unavailable", reply.Error);
            return Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        }
        finally
        {
            KillIfRunning(process);
        }
    }

    private static async Task<double> MeasureSamplerProcessFailClosedStartAsync(string workerExe, CancellationToken ct)
    {
        var t0 = Stopwatch.GetTimestamp();
        var reply = await RunSamplerProcessOnceAsync(
            workerExe,
            new ReadOnlySamplerStart(new WindowStamp(0, 0, 0, 0, default, 96), DateTimeOffset.UtcNow.AddMinutes(1)),
            ct);
        Assert.IsFalse(reply.Ok);
        Assert.AreEqual("window_unavailable", reply.Error);
        return Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
    }

    private static async Task<ReadOnlySamplerReply> RunSamplerProcessOnceAsync(
        string workerExe,
        ReadOnlySamplerStart start,
        CancellationToken ct)
    {
        using var process = StartWorkerProcess(workerExe, ReadOnlySamplerProtocol.WorkerModeArg);
        try
        {
            var stderrDrain = process.StandardError.BaseStream.CopyToAsync(Stream.Null, ct);
            await WindowProtocol.WriteAsync(process.StandardInput.BaseStream, start, ReadOnlySamplerProtocol.RequestLimit, ct);
            await WindowProtocol.WriteAsync(
                process.StandardInput.BaseStream,
                new ReadOnlySamplerCommand(ReadOnlySamplerCommand.SampleKind, 1),
                ReadOnlySamplerProtocol.RequestLimit,
                ct);
            var reply = await WindowProtocol.ReadAsync<ReadOnlySamplerReply>(
                process.StandardOutput.BaseStream,
                ReadOnlySamplerProtocol.ReplyLimit,
                ct);
            await process.WaitForExitAsync(ct);
            await stderrDrain;
            Assert.AreEqual(0, process.ExitCode);
            return reply;
        }
        finally
        {
            KillIfRunning(process);
        }
    }

    private static Process StartWorkerProcess(string workerExe, string? extraArg)
    {
        var psi = new ProcessStartInfo(workerExe)
        {
            WorkingDirectory = Path.GetDirectoryName(workerExe)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        if (!string.IsNullOrWhiteSpace(extraArg))
            psi.ArgumentList.Add(extraArg);

        var process = new Process { StartInfo = psi };
        Assert.IsTrue(process.Start(), "Worker process failed to start.");
        return process;
    }

    private static void KillIfRunning(Process process)
    {
        if (!process.HasExited)
        {
            try { process.Kill(); }
            catch (InvalidOperationException) { }
        }
    }

    private static double[] MeasureSyncSamples(int count, Action action)
    {
        var samples = new double[count];
        for (var i = 0; i < count; i++)
        {
            var t0 = Stopwatch.GetTimestamp();
            action();
            samples[i] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        }
        return samples;
    }

    private static double Percentile(double[] samples, double p)
    {
        var sorted = samples.OrderBy(x => x).ToArray();
        var idx = Math.Clamp((int)Math.Ceiling(sorted.Length * (p / 100.0)) - 1, 0, sorted.Length - 1);
        return sorted[idx];
    }

    private static Mat BuildSyntheticUiMat(int width, int height)
    {
        var mat = new Mat(height, width, MatType.CV_8UC3, new Scalar(245, 245, 245));
        Cv2.Rectangle(mat, new Rect(0, 0, width, 48), new Scalar(230, 230, 235), -1);
        for (var x = 16; x < width - 64; x += 64)
            Cv2.Rectangle(mat, new Rect(x, 10, 48, 28), new Scalar(80, 120, 180), 2);
        Cv2.Rectangle(mat, new Rect(0, 48, 240, height - 48), new Scalar(238, 240, 242), -1);
        for (var y = 64; y < height - 32; y += 36)
        {
            Cv2.Rectangle(mat, new Rect(16, y, 180, 22), new Scalar(120, 120, 120), 1);
            Cv2.Rectangle(mat, new Rect(260, y, width - 290, 24), new Scalar(180, 180, 190), 1);
        }
        return mat;
    }

    private static byte[] BuildSyntheticBgra32(int width, int height)
    {
        var buf = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var off = ((y * width) + x) * 4;
                buf[off] = (byte)(210 - (y % 40));
                buf[off + 1] = (byte)(220 - (x % 30));
                buf[off + 2] = 230;
                buf[off + 3] = 255;
            }
        }
        return buf;
    }

    private sealed class SamplerQuantTestClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class SyntheticReadOnlyBackend(
        WindowStamp initialStamp,
        byte[] bgra,
        int width,
        int height) : IReadOnlyWindowSamplerBackend
    {
        public WindowStamp CurrentStamp { get; set; } = initialStamp;
        public string? DesktopBlockReason { get; set; }
        public Exception? ThrowOnCapture { get; set; }
        public int CaptureCalls { get; private set; }

        public string? CheckInteractiveDesktopBlocked() => DesktopBlockReason;

        public WindowStamp? InspectWindow(long handle, out bool visible, out bool minimized)
        {
            visible = true;
            minimized = false;
            return CurrentStamp;
        }

        public string? CheckProcessIntegrity(int targetPid) => null;

        public Task<byte[]> CaptureLumaThumbnailAsync(WindowStamp window, int targetWidth, int targetHeight, CancellationToken ct)
        {
            CaptureCalls++;
            if (ThrowOnCapture is not null)
                throw ThrowOnCapture;

            var luma = ReadOnlySamplerLoop.DownsampleBgra32ToLuma(bgra, width, height, targetWidth, targetHeight);
            return Task.FromResult(luma);
        }
    }
}
