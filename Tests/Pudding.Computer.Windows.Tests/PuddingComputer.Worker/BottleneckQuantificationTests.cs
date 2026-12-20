using System.Diagnostics;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenCvSharp;
using Pudding.Contracts.Computer;
using PuddingComputer.Connection;
using PuddingComputer.UIAutomation;
using PuddingComputer.Worker;

namespace PuddingComputer.WorkerTests;

/// <summary>
/// M4 Bottleneck Quantification (§5 后续再评估连续观察 / §6 M4):
/// Measures Worker process startup + IPC, synthetic UIA projection, synthetic PNG encoding + visual analysis,
/// and ComputerWindowSession snapshot round-trip on a single monotonic clock (<see cref="Stopwatch.GetTimestamp"/>).
/// Real desktop window WGC capture &amp; live FlaUI enumeration on external apps remain marked "待测".
/// </summary>
[TestClass]
[TestCategory("Component.PuddingComputer.Worker")]
public sealed class BottleneckQuantificationTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task MeasureSyntheticObservationBottleneckBreakdown_MonotonicClock()
    {
        var workerExe = Path.Combine(AppContext.BaseDirectory, "PuddingComputer.Worker.exe");
        Assert.IsTrue(File.Exists(workerExe), $"Expected worker executable at {workerExe}");

        // 1. Worker process startup + stdin/stdout IPC round-trip (handle=0 exits immediately without touching desktop).
        var workerColdMs = await MeasureWorkerProcessRoundTripMsAsync(workerExe, CancellationToken.None);
        var workerWarmSamples = new double[10];
        for (var i = 0; i < workerWarmSamples.Length; i++)
            workerWarmSamples[i] = await MeasureWorkerProcessRoundTripMsAsync(workerExe, CancellationToken.None);

        // 2. UIA control projection on synthetic 200-node and 500-node control trees (live FlaUI on real apps = 待测).
        var nodes200 = BuildSyntheticUiaNodes(200);
        var nodes500 = BuildSyntheticUiaNodes(500);
        _ = ControlProjection.Project(nodes200); // warmup JIT
        var uiaProj200Samples = MeasureSyncSamples(20, () => Assert.HasCount(200, ControlProjection.Project(nodes200)));
        var uiaProj500Samples = MeasureSyncSamples(20, () => Assert.HasCount(500, ControlProjection.Project(nodes500)));

        // 3. Synthetic 1280x720 image PNG encoding + WindowVisual.Analyze (tile SHA256 + OpenCV regions + marked PNG).
        using var frame720 = BuildSyntheticUiMat(1280, 720);
        var frameRect720 = new PhysicalRect(0, 0, 1280, 720);
        var warmupPng = frame720.ToBytes(".png");
        _ = WindowVisual.Analyze(warmupPng, frameRect720, frameRect720); // warmup OpenCV/JIT

        byte[] encodedPng = warmupPng;
        var pngEncode720Samples = MeasureSyncSamples(10, () =>
        {
            encodedPng = frame720.ToBytes(".png");
            Assert.IsGreaterThan(0, encodedPng.Length);
        });
        var visualAnalyze720Samples = MeasureSyncSamples(10, () =>
        {
            var (map, marked) = WindowVisual.Analyze(encodedPng, frameRect720, frameRect720);
            Assert.IsNotNull(marked);
            Assert.IsGreaterThan(0, map.Targets.Length);
        });

        // 4. Snapshot round-trip via ComputerWindowSession with synthetic in-process worker (200 controls + 720p PNG).
        var projected200 = ControlProjection.Project(nodes200);
        var (map720, marked720) = WindowVisual.Analyze(encodedPng, frameRect720, frameRect720);
        var stamp = new WindowStamp(0x1001, 4242, 638000000000000000L, 88, frameRect720, 96);
        var syntheticWorker = new SyntheticInProcessWorker(stamp, projected200, encodedPng, 1280, 720, map720, marked720);
        var session = new ComputerWindowSession(syntheticWorker, TimeProvider.System);
        var owner = new ComputerPrincipal("ws-m4", "chat-m4", "agent-m4", "run-m4", null, false);

        // Warmup
        var warmObs = await session.ObserveAsync(owner, 0x1001, control: true, image: true, diff: false, CancellationToken.None, visual: true);
        Assert.IsNull(warmObs.Error);

        var sessionControlSamples = new double[20];
        var sessionVisualSamples = new double[20];
        for (var i = 0; i < 20; i++)
        {
            var t0 = Stopwatch.GetTimestamp();
            var obsCtrl = await session.ObserveAsync(owner, 0x1001, control: true, image: false, diff: false, CancellationToken.None, visual: false);
            sessionControlSamples[i] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            Assert.IsNull(obsCtrl.Error);

            var t1 = Stopwatch.GetTimestamp();
            var obsVis = await session.ObserveAsync(owner, 0x1001, control: true, image: true, diff: false, CancellationToken.None, visual: true);
            sessionVisualSamples[i] = Stopwatch.GetElapsedTime(t1).TotalMilliseconds;
            Assert.IsNull(obsVis.Error);
        }

        // Report all monotonic measurements clearly to TestContext for M4 bottleneck baseline record.
        TestContext.WriteLine($"[M4 Bottleneck Monotonic Breakdown]");
        TestContext.WriteLine($"  WorkerProcessStart+IPC (cold, handle=0): {workerColdMs:F2} ms");
        TestContext.WriteLine($"  WorkerProcessStart+IPC (warm n=10):      P50={Percentile(workerWarmSamples, 50):F2} ms, P95={Percentile(workerWarmSamples, 95):F2} ms, Mean={workerWarmSamples.Average():F2} ms");
        TestContext.WriteLine($"  UiaProjection (200 nodes, n=20):         P50={Percentile(uiaProj200Samples, 50):F3} ms, P95={Percentile(uiaProj200Samples, 95):F3} ms, Mean={uiaProj200Samples.Average():F3} ms");
        TestContext.WriteLine($"  UiaProjection (500 nodes, n=20):         P50={Percentile(uiaProj500Samples, 50):F3} ms, P95={Percentile(uiaProj500Samples, 95):F3} ms, Mean={uiaProj500Samples.Average():F3} ms");
        TestContext.WriteLine($"  PngEncode (1280x720, n=10):              P50={Percentile(pngEncode720Samples, 50):F2} ms, P95={Percentile(pngEncode720Samples, 95):F2} ms, Mean={pngEncode720Samples.Average():F2} ms ({encodedPng.Length} bytes)");
        TestContext.WriteLine($"  WindowVisual.Analyze (1280x720, n=10):   P50={Percentile(visualAnalyze720Samples, 50):F2} ms, P95={Percentile(visualAnalyze720Samples, 95):F2} ms, Mean={visualAnalyze720Samples.Average():F2} ms");
        TestContext.WriteLine($"  SessionRoundTrip in-proc Ctrl (n=20):    P50={Percentile(sessionControlSamples, 50):F3} ms, P95={Percentile(sessionControlSamples, 95):F3} ms");
        TestContext.WriteLine($"  SessionRoundTrip in-proc Visual (n=20):  P50={Percentile(sessionVisualSamples, 50):F3} ms, P95={Percentile(sessionVisualSamples, 95):F3} ms");
        TestContext.WriteLine($"  Estimated Full Visual Snapshot RoundTrip (WorkerWarmP50 + PngEncodeP50 + VisualAnalyzeP50): " +
            $"{Percentile(workerWarmSamples, 50) + Percentile(pngEncode720Samples, 50) + Percentile(visualAnalyze720Samples, 50):F2} ms (excl. live WGC/FlaUI = 待测)");

        Assert.IsGreaterThan(0, workerColdMs);
        Assert.IsGreaterThan(0, Percentile(workerWarmSamples, 50));
        Assert.IsGreaterThan(0, Percentile(pngEncode720Samples, 50));
        Assert.IsGreaterThan(0, Percentile(visualAnalyze720Samples, 50));
    }

    private static async Task<double> MeasureWorkerProcessRoundTripMsAsync(string workerExe, CancellationToken ct)
    {
        var t0 = Stopwatch.GetTimestamp();
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(workerExe)
            {
                WorkingDirectory = Path.GetDirectoryName(workerExe)!,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            }
        };
        Assert.IsTrue(process.Start(), "Worker process failed to start.");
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
            Assert.AreEqual(ComputerCompletion.Blocked, reply.Completion);
            Assert.AreEqual("window_unavailable", reply.Error);
            return Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(); }
                catch (InvalidOperationException) { }
            }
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

    private static UiaNode[] BuildSyntheticUiaNodes(int count)
    {
        var nodes = new UiaNode[count];
        for (var i = 0; i < count; i++)
        {
            nodes[i] = new UiaNode(
                $"n{i}",
                $"ctrl_{i}",
                $"Control {i}",
                i % 5 == 0 ? "Edit" : "Button",
                i % 5 == 0 ? "Edit" : "Button",
                new PhysicalRect((i % 10) * 120, (i / 10) * 32, 110, 26),
                true,
                false,
                true,
                i % 5 == 0 ? ["Value"] : ["Invoke"],
                i == 0 ? null : "n0")
            {
                RuntimeId = $"42/{i + 1}",
                Value = i % 5 == 0 ? $"value-{i}" : null,
            };
        }
        return nodes;
    }

    private static Mat BuildSyntheticUiMat(int width, int height)
    {
        var mat = new Mat(height, width, MatType.CV_8UC3, new Scalar(245, 245, 245));
        // Toolbar strip with dense button boxes
        Cv2.Rectangle(mat, new Rect(0, 0, width, 48), new Scalar(230, 230, 235), -1);
        for (var x = 16; x < width - 64; x += 64)
            Cv2.Rectangle(mat, new Rect(x, 10, 48, 28), new Scalar(80, 120, 180), 2);
        // Sidebar tree & main list rows
        Cv2.Rectangle(mat, new Rect(0, 48, 240, height - 48), new Scalar(238, 240, 242), -1);
        for (var y = 64; y < height - 32; y += 36)
        {
            Cv2.Rectangle(mat, new Rect(16, y, 180, 22), new Scalar(120, 120, 120), 1);
            Cv2.Rectangle(mat, new Rect(260, y, width - 290, 24), new Scalar(180, 180, 190), 1);
        }
        return mat;
    }

    private sealed class SyntheticInProcessWorker(
        WindowStamp stamp,
        ObservedControl[] controls,
        byte[] png,
        int width,
        int height,
        WindowImageMap map,
        byte[]? marked) : IComputerWorker
    {
        public Task<WorkerReply> SendAsync(WorkerRequest request, CancellationToken cancellation) =>
            Task.FromResult(new WorkerReply(
                ComputerCompletion.Verified,
                Window: stamp,
                Controls: request.Visual ? [] : controls,
                Incomplete: false,
                Availability: "Available",
                Png: request.Scope.HasFlag(ComputerScope.CaptureWindow) ? png : null,
                Width: request.Scope.HasFlag(ComputerScope.CaptureWindow) ? width : 0,
                Height: request.Scope.HasFlag(ComputerScope.CaptureWindow) ? height : 0,
                Map: request.Visual ? map : null,
                Marked: request.Visual ? marked : null));
    }
}
