using System.Text.Json;
using PuddingCode.Observability;

namespace PuddingRuntimeTests.Tools;

[TestClass]
[TestCategory("Component.PuddingRuntime")]
public sealed class HostMetricsServiceTests
{
    [TestMethod]
    public void ComputeCpuUsagePercent_ComputesExpectedAndHandlesEdgeCases()
    {
        // deltaTotal = 1000, deltaIdle = 250 => busy = 750 => 75.0%
        Assert.AreEqual(75.0, HostMetricsCalculator.ComputeCpuUsagePercent(100, 500, 350, 1500));
        // 100% idle => 0.0%
        Assert.AreEqual(0.0, HostMetricsCalculator.ComputeCpuUsagePercent(100, 500, 1100, 1500));
        // 0% idle => 100.0%
        Assert.AreEqual(100.0, HostMetricsCalculator.ComputeCpuUsagePercent(100, 500, 100, 1500));
        // non-advancing total ticks => null
        Assert.IsNull(HostMetricsCalculator.ComputeCpuUsagePercent(100, 500, 100, 500));
    }

    [TestMethod]
    public void ComputeProcessCpuPercent_NormalizesByLogicalProcessorCount()
    {
        // 4 cores, elapsed = 1000ms => 4000ms total capacity; deltaCpu = 1000ms => 25.0%
        var pct = HostMetricsCalculator.ComputeProcessCpuPercent(
            TimeSpan.FromSeconds(10),
            TimeSpan.FromSeconds(11),
            TimeSpan.FromSeconds(1),
            logicalProcessorCount: 4);

        Assert.AreEqual(25.0, pct);
        Assert.IsNull(HostMetricsCalculator.ComputeProcessCpuPercent(
            TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(4),
            TimeSpan.FromSeconds(1),
            logicalProcessorCount: 4));
    }

    [TestMethod]
    public void EvaluateDiskSpace_FlagsLowSpaceByPercentAndByBytes()
    {
        const long GiB = 1024L * 1024 * 1024;

        // Healthy: 100 GiB total, 40 GiB free (40%)
        var ok = HostMetricsCalculator.EvaluateDiskSpace(100 * GiB, 40 * GiB, 10.0, 5 * GiB);
        Assert.IsFalse(ok.IsLowSpace);
        Assert.IsNull(ok.AlertReason);
        Assert.AreEqual(60.0, ok.UsedPercent);
        Assert.AreEqual(40.0, ok.FreePercent);

        // Low by percent only: 1000 GiB total, 50 GiB free (5%, >= 5 GiB)
        var lowPct = HostMetricsCalculator.EvaluateDiskSpace(1000 * GiB, 50 * GiB, 10.0, 5 * GiB);
        Assert.IsTrue(lowPct.IsLowSpace);
        Assert.AreEqual("low-free-percent", lowPct.AlertReason);

        // Low by bytes only: 20 GiB total, 4 GiB free (20%, < 5 GiB)
        var lowBytes = HostMetricsCalculator.EvaluateDiskSpace(20 * GiB, 4 * GiB, 10.0, 5 * GiB);
        Assert.IsTrue(lowBytes.IsLowSpace);
        Assert.AreEqual("low-free-bytes", lowBytes.AlertReason);

        // Both: 100 GiB total, 2 GiB free (2% and < 5 GiB)
        var both = HostMetricsCalculator.EvaluateDiskSpace(100 * GiB, 2 * GiB, 10.0, 5 * GiB);
        Assert.IsTrue(both.IsLowSpace);
        Assert.AreEqual("low-free-percent-and-bytes", both.AlertReason);
    }

    [TestMethod]
    public void SelectTopProcesses_SortsDeterministicallyByMemoryAndCpu()
    {
        var items = new List<HostProcessItem>
        {
            new() { Pid = 101, Name = "alpha", WorkingSetBytes = 500, CpuPercent = 12.5, TotalProcessorTimeSeconds = 5, IsCurrentProcess = false },
            new() { Pid = 202, Name = "beta", WorkingSetBytes = 900, CpuPercent = 2.0, TotalProcessorTimeSeconds = 2, IsCurrentProcess = false },
            new() { Pid = 303, Name = "gamma", WorkingSetBytes = 300, CpuPercent = 45.0, TotalProcessorTimeSeconds = 20, IsCurrentProcess = true },
            new() { Pid = 404, Name = "system", WorkingSetBytes = 700, CpuPercent = null, TotalProcessorTimeSeconds = null, IsCurrentProcess = false },
        };

        var byMemory = HostMetricsCalculator.SelectTopProcesses(items, topN: 2, sortBy: "memory");
        Assert.AreEqual(2, byMemory.Count);
        Assert.AreEqual(202, byMemory[0].Pid);
        Assert.AreEqual(404, byMemory[1].Pid);

        var byCpu = HostMetricsCalculator.SelectTopProcesses(items, topN: 3, sortBy: "cpu");
        Assert.AreEqual(3, byCpu.Count);
        Assert.AreEqual(303, byCpu[0].Pid);
        Assert.AreEqual(101, byCpu[1].Pid);
        Assert.AreEqual(202, byCpu[2].Pid);
    }

    [TestMethod]
    public void LinuxParsers_ParseProcStatAndProcMemInfo()
    {
        const string stat = """
            cpu  200 50 150 500 100 0 0 0 0 0
            cpu0 100 25 75 250 50 0 0 0 0 0
            """;
        Assert.IsTrue(HostMetricsCalculator.TryParseLinuxProcStat(stat, out var idle, out var total));
        Assert.AreEqual(600UL, idle);
        Assert.AreEqual(1000UL, total);

        const string memInfoWithAvail = """
            MemTotal:       16384000 kB
            MemFree:         2000000 kB
            MemAvailable:    8192000 kB
            """;
        Assert.IsTrue(HostMetricsCalculator.TryParseLinuxMemInfo(memInfoWithAvail, out var totalBytes, out var availBytes));
        Assert.AreEqual(16384000L * 1024, totalBytes);
        Assert.AreEqual(8192000L * 1024, availBytes);

        const string memInfoLegacy = """
            MemTotal:       8000 kB
            MemFree:        1000 kB
            Buffers:         500 kB
            Cached:         1500 kB
            """;
        Assert.IsTrue(HostMetricsCalculator.TryParseLinuxMemInfo(memInfoLegacy, out var legacyTotal, out var legacyAvail));
        Assert.AreEqual(8000L * 1024, legacyTotal);
        Assert.AreEqual(3000L * 1024, legacyAvail);
    }

    [TestMethod]
    public void RedactCommandLine_MasksSensitiveValues()
    {
        var raw = "dotnet app.dll --api-key sk-live-12345 --token=abc999 password=my-secret Authorization: Bearer jwt.payload.sig";
        var redacted = HostMetricsCalculator.RedactCommandLine(raw);

        Assert.IsNotNull(redacted);
        Assert.IsFalse(redacted.Contains("sk-live-12345", StringComparison.Ordinal));
        Assert.IsFalse(redacted.Contains("abc999", StringComparison.Ordinal));
        Assert.IsFalse(redacted.Contains("my-secret", StringComparison.Ordinal));
        Assert.IsFalse(redacted.Contains("jwt.payload.sig", StringComparison.Ordinal));
        StringAssert.Contains(redacted, "***");
    }

    [TestMethod]
    public async Task CollectAsync_ComputesMetricsFromTwoSamplesAndReusesRecentBaseline()
    {
        var provider = new FakeHostMetricsProvider();
        var service = new HostMetricsService(provider, sampleDelay: TimeSpan.Zero);

        var first = await service.CollectAsync(new HostMetricsQuery { TopN = 2, SortBy = "cpu" });
        Assert.IsTrue(first.Cpu.Available);
        Assert.AreEqual(40.0, first.Cpu.SystemUsagePercent);
        Assert.AreEqual(12.5, first.Cpu.ProcessUsagePercent);
        Assert.AreEqual(4, first.Cpu.LogicalProcessorCount);

        Assert.IsTrue(first.Memory.Available);
        Assert.IsNotNull(first.Memory.Managed);
        Assert.IsTrue(first.Memory.Managed.TotalAllocatedBytes > 0);
        Assert.IsTrue(first.Memory.Managed.HeapAfterGcBytes >= first.Memory.Managed.LargeObjectHeapAfterGcBytes);
        Assert.AreEqual(50.0, first.Memory.UsedPercent);
        Assert.AreEqual(128L * 1024 * 1024, first.Memory.ProcessWorkingSetBytes);

        Assert.IsTrue(first.Disks.Available);
        Assert.AreEqual(2, first.Disks.Drives.Count);
        Assert.AreEqual(1, first.Disks.LowSpaceCount);
        Assert.IsTrue(first.Disks.Drives.Single(d => d.Name == "D:\\").IsLowSpace);

        Assert.IsTrue(first.Processes.Available);
        Assert.AreEqual(2, first.Processes.TopProcesses.Count);
        Assert.AreEqual("cpu", first.Processes.SortBy);
        // Process 200 used 2000ms out of 4000ms (50.0%), Process 100 used 500ms (12.5%)
        Assert.AreEqual(200, first.Processes.TopByCpu[0].Pid);
        Assert.AreEqual(50.0, first.Processes.TopByCpu[0].CpuPercent);
        // By memory: Process 300 has 800MB, Process 200 has 400MB
        Assert.AreEqual(300, first.Processes.TopByMemory[0].Pid);

        // Second call within reuse window [250ms, 30s] only reads once more (total 3 samples, not 4)
        var second = await service.CollectAsync(new HostMetricsQuery { TopN = 2, SortBy = "memory" });
        Assert.AreEqual(3, provider.CpuSampleReads);
        Assert.AreEqual("memory", second.Processes.SortBy);
        Assert.AreEqual(300, second.Processes.TopProcesses[0].Pid);
    }

    [TestMethod]
    public async Task CollectAsync_WhenProbesFailOrUnavailable_DegradesGracefullyWithoutThrowing()
    {
        var provider = new FailingHostMetricsProvider();
        var service = new HostMetricsService(provider, sampleDelay: TimeSpan.Zero);

        var snapshot = await service.CollectAsync(new HostMetricsQuery { TopN = 5, SortBy = "cpu" });

        Assert.IsNotNull(snapshot);
        Assert.IsFalse(snapshot.Cpu.Available);
        Assert.AreEqual("unavailable", snapshot.Cpu.Source);
        Assert.IsFalse(string.IsNullOrWhiteSpace(snapshot.Cpu.UnavailableReason));

        Assert.IsFalse(snapshot.Memory.Available);
        Assert.IsFalse(string.IsNullOrWhiteSpace(snapshot.Memory.UnavailableReason));

        Assert.IsFalse(snapshot.Disks.Available);
        Assert.AreEqual(0, snapshot.Disks.Drives.Count);

        Assert.IsFalse(snapshot.Processes.Available);
        Assert.AreEqual(0, snapshot.Processes.TopProcesses.Count);
        Assert.IsTrue(snapshot.Warnings.Count > 0);
    }

    [TestMethod]
    public async Task CollectAsync_OnRealHost_ReturnsMetricsWithoutLeakingSecrets()
    {
        var service = new HostMetricsService();
        var snapshot = await service.CollectAsync(new HostMetricsQuery { TopN = 5, SortBy = "memory" });

        Assert.IsTrue(snapshot.Platform.LogicalProcessorCount >= 1);
        Assert.IsTrue(snapshot.Memory.ProcessWorkingSetBytes > 0);
        Assert.IsTrue(snapshot.Disks.Available);
        Assert.IsTrue(snapshot.Processes.Available);
        Assert.IsTrue(snapshot.Processes.TopByMemory.Count > 0);

        if (OperatingSystem.IsWindows())
        {
            Assert.IsTrue(snapshot.Cpu.Available, snapshot.Cpu.UnavailableReason);
            Assert.IsTrue(snapshot.Memory.Available, snapshot.Memory.UnavailableReason);
            Assert.IsTrue(snapshot.Memory.TotalBytes > 0);
        }

        var json = JsonSerializer.Serialize(snapshot, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        });
        var lower = json.ToLowerInvariant();
        foreach (var forbidden in new[] { "controltoken", "apikey", "api_key", "connectionstring", "commandline", "environmentvariables" })
        {
            Assert.IsFalse(lower.Contains(forbidden, StringComparison.Ordinal), $"Host metrics must not contain '{forbidden}'.");
        }
    }

    private sealed class FakeHostMetricsProvider : IHostMetricsProvider
    {
        private DateTimeOffset _now = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        public int CpuSampleReads { get; private set; }

        public DateTimeOffset GetUtcNow()
        {
            var current = _now;
            _now = _now.AddSeconds(1);
            return current;
        }

        public int GetLogicalProcessorCount() => 4;

        public HostPlatformInfo ReadPlatformInfo() => new()
        {
            OsDescription = "FakeOS 1.0",
            OsArchitecture = "X64",
            ProcessArchitecture = "X64",
            FrameworkDescription = ".NET 10.0",
            LogicalProcessorCount = 4,
            UptimeSeconds = 3600,
        };

        public SystemCpuSampleResult TryReadSystemCpuSample()
        {
            CpuSampleReads++;
            // Step 1: idle=1000, total=2000
            // Step 2: idle=1600, total=3000 => deltaIdle=600, deltaTotal=1000 => 40.0%
            // Step 3: idle=2100, total=4000 => deltaIdle=500, deltaTotal=1000 => 50.0%
            var idle = CpuSampleReads switch
            {
                1 => 1000UL,
                2 => 1600UL,
                _ => 2100UL,
            };
            var total = 1000UL + (ulong)CpuSampleReads * 1000UL;
            return new SystemCpuSampleResult(
                true,
                new SystemCpuCounters(idle, total, "windows-get-system-times"),
                "windows-get-system-times");
        }

        public double? TryReadLoadAverage1m() => null;

        public ProcessCpuReading TryReadCurrentProcessCpu() =>
            new(100, TimeSpan.FromMilliseconds(CpuSampleReads * 500), 128L * 1024 * 1024, 256L * 1024 * 1024);

        public MemorySampleResult TryReadMemory()
        {
            const long GiB = 1024L * 1024 * 1024;
            return new MemorySampleResult(true, 16 * GiB, 8 * GiB, "windows-global-memory-status");
        }

        public DiskSampleResult TryReadDisks()
        {
            const long GiB = 1024L * 1024 * 1024;
            return new DiskSampleResult(
                true,
                [
                    new RawDiskDrive("C:\\", "System", "NTFS", "Fixed", 500 * GiB, 200 * GiB),
                    new RawDiskDrive("D:\\", "Data", "NTFS", "Fixed", 100 * GiB, 3 * GiB),
                ],
                []);
        }

        public ProcessSnapshotResult TryReadProcesses()
        {
            const long MiB = 1024L * 1024;
            return new ProcessSnapshotResult(
                true,
                CurrentProcessId: 100,
                TotalProcessCount: 3,
                [
                    new RawProcessSample(100, "PuddingAgent", 128 * MiB, TimeSpan.FromMilliseconds(CpuSampleReads * 500), "2026-12-28T10:00:00Z"),
                    new RawProcessSample(200, "worker", 400 * MiB, TimeSpan.FromMilliseconds(CpuSampleReads * 2000), "2026-12-28T10:05:00Z"),
                    new RawProcessSample(300, "db", 800 * MiB, null, null),
                ],
                []);
        }
    }

    private sealed class FailingHostMetricsProvider : IHostMetricsProvider
    {
        public DateTimeOffset GetUtcNow() => new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        public int GetLogicalProcessorCount() => 2;
        public HostPlatformInfo ReadPlatformInfo() => new()
        {
            OsDescription = "UnsupportedOS",
            OsArchitecture = "Arm64",
            ProcessArchitecture = "Arm64",
            FrameworkDescription = ".NET 10.0",
            LogicalProcessorCount = 2,
            UptimeSeconds = null,
        };
        public SystemCpuSampleResult TryReadSystemCpuSample() => throw new PlatformNotSupportedException("no perf counter");
        public double? TryReadLoadAverage1m() => throw new PlatformNotSupportedException();
        public ProcessCpuReading TryReadCurrentProcessCpu() => new(42, null, 1024, null);
        public MemorySampleResult TryReadMemory() => new(false, null, null, "unavailable", "Memory probe unavailable");
        public DiskSampleResult TryReadDisks() => throw new UnauthorizedAccessException("disk denied");
        public ProcessSnapshotResult TryReadProcesses() => new(false, 42, 0, [], [], "Process enumeration unavailable");
    }
}
