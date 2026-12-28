using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace PuddingCode.Observability;

/// <summary>
/// 底层系统指标原始采样端口：用于解耦操作系统 API 与计算逻辑，便于确定性单元测试和降级测试。
/// </summary>
public interface IHostMetricsProvider
{
    DateTimeOffset GetUtcNow();
    int GetLogicalProcessorCount();
    HostPlatformInfo ReadPlatformInfo();
    SystemCpuSampleResult TryReadSystemCpuSample();
    double? TryReadLoadAverage1m();
    ProcessCpuReading TryReadCurrentProcessCpu();
    MemorySampleResult TryReadMemory();
    DiskSampleResult TryReadDisks();
    ProcessSnapshotResult TryReadProcesses();
}

public sealed record SystemCpuCounters(
    ulong IdleTicks,
    ulong TotalTicks,
    string Source);

public sealed record SystemCpuSampleResult(
    bool Available,
    SystemCpuCounters? Counters,
    string Source,
    string? UnavailableReason = null);

public sealed record ProcessCpuReading(
    int ProcessId,
    TimeSpan? TotalProcessorTime,
    long WorkingSetBytes,
    long? PrivateMemoryBytes);

public sealed record MemorySampleResult(
    bool Available,
    long? TotalBytes,
    long? AvailableBytes,
    string Source,
    string? UnavailableReason = null);

public sealed record RawDiskDrive(
    string Name,
    string? VolumeLabel,
    string? DriveFormat,
    string DriveType,
    long TotalBytes,
    long FreeBytes);

public sealed record DiskSampleResult(
    bool Available,
    IReadOnlyList<RawDiskDrive> Drives,
    IReadOnlyList<string> Warnings,
    string? UnavailableReason = null);

public sealed record RawProcessSample(
    int Pid,
    string Name,
    long WorkingSetBytes,
    TimeSpan? TotalProcessorTime,
    string? StartedAtUtc);

public sealed record ProcessSnapshotResult(
    bool Available,
    int CurrentProcessId,
    int TotalProcessCount,
    IReadOnlyList<RawProcessSample> Processes,
    IReadOnlyList<string> Warnings,
    string? UnavailableReason = null);

/// <summary>
/// 本机性能指标采集服务默认实现。
/// <para>
/// 维护上一次 CPU/进程采样基准：若距上次采样在 [250ms, 30s] 窗口内，直接复用上次基准零延迟计算 CPU%；
/// 否则进行一次短窗口采样（默认 200ms），保证首次调用也能得到真实的整机与进程 CPU 占用率。
/// </para>
/// </summary>
public sealed class HostMetricsService : IHostMetricsService
{
    private static readonly TimeSpan MinReuseInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan MaxReuseInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DefaultSampleDelay = TimeSpan.FromMilliseconds(200);

    private readonly IHostMetricsProvider _provider;
    private readonly TimeSpan _sampleDelay;
    private readonly object _sync = new();
    private SampleBaseline? _lastBaseline;

    public HostMetricsService()
        : this(new DefaultHostMetricsProvider(), DefaultSampleDelay)
    {
    }

    public HostMetricsService(IHostMetricsProvider provider, TimeSpan? sampleDelay = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _sampleDelay = sampleDelay ?? DefaultSampleDelay;
    }

    public async Task<HostMetricsSnapshot> CollectAsync(
        HostMetricsQuery? query = null,
        CancellationToken ct = default)
    {
        query ??= new HostMetricsQuery();
        var topN = Math.Clamp(query.TopN, 1, HostMetricsQuery.MaxTopN);
        var sortBy = HostMetricsCalculator.NormalizeSortBy(query.SortBy);
        var lowPercentThreshold = Math.Clamp(query.DiskLowPercentThreshold, 0.0, 100.0);
        var lowFreeBytesThreshold = Math.Max(0L, query.DiskLowFreeBytesThreshold);

        var warnings = new List<string>();
        var logicalCores = Math.Max(1, SafeCall(() => _provider.GetLogicalProcessorCount(), Environment.ProcessorCount));
        var platform = SafeCall(
            () => _provider.ReadPlatformInfo(),
            new HostPlatformInfo
            {
                OsDescription = RuntimeInformation.OSDescription,
                OsArchitecture = RuntimeInformation.OSArchitecture.ToString(),
                ProcessArchitecture = RuntimeInformation.ProcessArchitecture.ToString(),
                FrameworkDescription = RuntimeInformation.FrameworkDescription,
                LogicalProcessorCount = logicalCores,
                UptimeSeconds = null,
            });

        // 1) CPU 与进程双点基线采样
        var now1 = SafeCall(() => _provider.GetUtcNow(), DateTimeOffset.UtcNow);
        SampleBaseline? previousBaseline;
        lock (_sync)
        {
            previousBaseline = _lastBaseline;
        }

        var canReusePrevious = previousBaseline is not null
            && (now1 - previousBaseline.CapturedAtUtc) >= MinReuseInterval
            && (now1 - previousBaseline.CapturedAtUtc) <= MaxReuseInterval;

        SampleBaseline baseline1;
        SampleBaseline baseline2;
        ProcessSnapshotResult finalProcessSnapshot;

        if (canReusePrevious)
        {
            baseline1 = previousBaseline!;
            baseline2 = CaptureBaseline(now1, out finalProcessSnapshot);
        }
        else
        {
            baseline1 = CaptureBaseline(now1, out _);
            if (_sampleDelay > TimeSpan.Zero)
            {
                await Task.Delay(_sampleDelay, ct);
            }

            var now2 = SafeCall(() => _provider.GetUtcNow(), DateTimeOffset.UtcNow);
            baseline2 = CaptureBaseline(now2, out finalProcessSnapshot);
        }

        lock (_sync)
        {
            _lastBaseline = baseline2;
        }

        var elapsed = baseline2.CapturedAtUtc - baseline1.CapturedAtUtc;
        var cpuMetrics = BuildCpuMetrics(baseline1, baseline2, elapsed, logicalCores, warnings);
        var memoryMetrics = BuildMemoryMetrics(baseline2.CurrentProcess, warnings);
        var diskMetrics = BuildDiskMetrics(lowPercentThreshold, lowFreeBytesThreshold, warnings);
        var processMetrics = BuildProcessMetrics(
            baseline1,
            finalProcessSnapshot,
            elapsed,
            logicalCores,
            topN,
            sortBy,
            warnings);

        return new HostMetricsSnapshot
        {
            CollectedAtUtc = baseline2.CapturedAtUtc.ToUniversalTime().ToString("O"),
            Platform = platform,
            Cpu = cpuMetrics,
            Memory = memoryMetrics,
            Disks = diskMetrics,
            Processes = processMetrics,
            Warnings = warnings,
        };
    }

    private SampleBaseline CaptureBaseline(DateTimeOffset capturedAtUtc, out ProcessSnapshotResult processSnapshot)
    {
        var systemCpu = SafeCall(
            () => _provider.TryReadSystemCpuSample(),
            new SystemCpuSampleResult(false, null, "unavailable", "Failed to read system CPU counters."));

        var currentProcess = SafeCall(
            () => _provider.TryReadCurrentProcessCpu(),
            new ProcessCpuReading(Environment.ProcessId, null, 0, null));

        processSnapshot = SafeCall(
            () => _provider.TryReadProcesses(),
            new ProcessSnapshotResult(false, Environment.ProcessId, 0, [], [], "Failed to enumerate host processes."));

        var processCpuMap = new Dictionary<int, (string Name, TimeSpan CpuTime)>();
        if (processSnapshot.Available)
        {
            foreach (var proc in processSnapshot.Processes)
            {
                if (proc.TotalProcessorTime.HasValue)
                {
                    processCpuMap[proc.Pid] = (proc.Name, proc.TotalProcessorTime.Value);
                }
            }
        }

        return new SampleBaseline(capturedAtUtc, systemCpu, currentProcess, processCpuMap);
    }

    private HostCpuMetrics BuildCpuMetrics(
        SampleBaseline first,
        SampleBaseline second,
        TimeSpan elapsed,
        int logicalCores,
        List<string> warnings)
    {
        double? systemUsage = null;
        string source = second.SystemCpu.Source;
        string? unavailableReason = second.SystemCpu.UnavailableReason;

        if (first.SystemCpu.Available
            && second.SystemCpu.Available
            && first.SystemCpu.Counters is not null
            && second.SystemCpu.Counters is not null)
        {
            systemUsage = HostMetricsCalculator.ComputeCpuUsagePercent(
                first.SystemCpu.Counters.IdleTicks,
                first.SystemCpu.Counters.TotalTicks,
                second.SystemCpu.Counters.IdleTicks,
                second.SystemCpu.Counters.TotalTicks);
        }
        else if (!string.IsNullOrWhiteSpace(unavailableReason))
        {
            warnings.Add($"cpu: {unavailableReason}");
        }

        double? processUsage = null;
        if (first.CurrentProcess.TotalProcessorTime.HasValue
            && second.CurrentProcess.TotalProcessorTime.HasValue
            && elapsed > TimeSpan.Zero)
        {
            processUsage = HostMetricsCalculator.ComputeProcessCpuPercent(
                first.CurrentProcess.TotalProcessorTime.Value,
                second.CurrentProcess.TotalProcessorTime.Value,
                elapsed,
                logicalCores);
        }

        var load1m = SafeCall(() => _provider.TryReadLoadAverage1m(), null);
        var available = systemUsage.HasValue;

        return new HostCpuMetrics
        {
            Available = available,
            SystemUsagePercent = systemUsage,
            ProcessUsagePercent = processUsage,
            LogicalProcessorCount = logicalCores,
            LoadAverage1m = load1m,
            Source = available ? source : "unavailable",
            UnavailableReason = available
                ? null
                : unavailableReason ?? "System CPU usage sample is unavailable on this platform.",
        };
    }

    private HostMemoryMetrics BuildMemoryMetrics(ProcessCpuReading currentProcess, List<string> warnings)
    {
        var sample = SafeCall(
            () => _provider.TryReadMemory(),
            new MemorySampleResult(false, null, null, "unavailable", "Failed to read host physical memory."));

        if (!sample.Available || !sample.TotalBytes.HasValue || sample.TotalBytes.Value <= 0)
        {
            var reason = sample.UnavailableReason ?? "Host physical memory metrics are unavailable on this platform.";
            warnings.Add($"memory: {reason}");
            return new HostMemoryMetrics
            {
                Available = false,
                TotalBytes = sample.TotalBytes,
                AvailableBytes = sample.AvailableBytes,
                UsedBytes = null,
                UsedPercent = null,
                ProcessWorkingSetBytes = Math.Max(0, currentProcess.WorkingSetBytes),
                ProcessPrivateMemoryBytes = currentProcess.PrivateMemoryBytes,
                Source = sample.Source,
                UnavailableReason = reason,
            };
        }

        var total = sample.TotalBytes.Value;
        long? availableBytes = sample.AvailableBytes.HasValue
            ? Math.Clamp(sample.AvailableBytes.Value, 0L, total)
            : null;
        long? usedBytes = availableBytes.HasValue ? Math.Max(0L, total - availableBytes.Value) : null;
        double? usedPercent = usedBytes.HasValue
            ? Math.Round(Math.Clamp(usedBytes.Value * 100.0 / total, 0.0, 100.0), 1)
            : null;

        return new HostMemoryMetrics
        {
            Available = true,
            TotalBytes = total,
            AvailableBytes = availableBytes,
            UsedBytes = usedBytes,
            UsedPercent = usedPercent,
            ProcessWorkingSetBytes = Math.Max(0, currentProcess.WorkingSetBytes),
            ProcessPrivateMemoryBytes = currentProcess.PrivateMemoryBytes,
            Source = sample.Source,
            UnavailableReason = null,
        };
    }

    private HostDiskMetrics BuildDiskMetrics(
        double lowPercentThreshold,
        long lowFreeBytesThreshold,
        List<string> warnings)
    {
        var sample = SafeCall(
            () => _provider.TryReadDisks(),
            new DiskSampleResult(false, [], [], "Failed to enumerate host disks."));

        foreach (var w in sample.Warnings)
        {
            warnings.Add($"disk: {w}");
        }

        if (!sample.Available)
        {
            var reason = sample.UnavailableReason ?? "Host disk metrics are unavailable.";
            warnings.Add($"disk: {reason}");
            return new HostDiskMetrics
            {
                Available = false,
                Drives = [],
                LowSpaceCount = 0,
                LowPercentThreshold = lowPercentThreshold,
                LowFreeBytesThreshold = lowFreeBytesThreshold,
                UnavailableReason = reason,
            };
        }

        var drives = new List<HostDiskDriveInfo>(sample.Drives.Count);
        foreach (var raw in sample.Drives)
        {
            if (raw.TotalBytes <= 0)
                continue;

            var eval = HostMetricsCalculator.EvaluateDiskSpace(
                raw.TotalBytes,
                raw.FreeBytes,
                lowPercentThreshold,
                lowFreeBytesThreshold);

            drives.Add(new HostDiskDriveInfo
            {
                Name = raw.Name,
                VolumeLabel = string.IsNullOrWhiteSpace(raw.VolumeLabel) ? null : raw.VolumeLabel,
                DriveFormat = string.IsNullOrWhiteSpace(raw.DriveFormat) ? null : raw.DriveFormat,
                DriveType = raw.DriveType,
                TotalBytes = raw.TotalBytes,
                FreeBytes = eval.FreeBytes,
                UsedBytes = eval.UsedBytes,
                UsedPercent = eval.UsedPercent,
                FreePercent = eval.FreePercent,
                IsLowSpace = eval.IsLowSpace,
                AlertReason = eval.AlertReason,
            });
        }

        drives.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        var lowSpaceCount = drives.Count(d => d.IsLowSpace);

        return new HostDiskMetrics
        {
            Available = true,
            Drives = drives,
            LowSpaceCount = lowSpaceCount,
            LowPercentThreshold = lowPercentThreshold,
            LowFreeBytesThreshold = lowFreeBytesThreshold,
            UnavailableReason = null,
        };
    }

    private static HostProcessMetrics BuildProcessMetrics(
        SampleBaseline firstBaseline,
        ProcessSnapshotResult snapshot,
        TimeSpan elapsed,
        int logicalCores,
        int topN,
        string sortBy,
        List<string> warnings)
    {
        foreach (var w in snapshot.Warnings)
        {
            warnings.Add($"process: {w}");
        }

        if (!snapshot.Available)
        {
            var reason = snapshot.UnavailableReason ?? "Host process list is unavailable.";
            warnings.Add($"process: {reason}");
            return new HostProcessMetrics
            {
                Available = false,
                TotalProcessCount = 0,
                SampledProcessCount = 0,
                TopN = topN,
                SortBy = sortBy,
                CurrentProcessId = snapshot.CurrentProcessId,
                TopProcesses = [],
                TopByMemory = [],
                TopByCpu = [],
                UnavailableReason = reason,
            };
        }

        var items = new List<HostProcessItem>(snapshot.Processes.Count);
        foreach (var proc in snapshot.Processes)
        {
            double? cpuPercent = null;
            if (proc.TotalProcessorTime.HasValue
                && elapsed > TimeSpan.Zero
                && firstBaseline.ProcessCpuTimes.TryGetValue(proc.Pid, out var prev)
                && string.Equals(prev.Name, proc.Name, StringComparison.OrdinalIgnoreCase))
            {
                cpuPercent = HostMetricsCalculator.ComputeProcessCpuPercent(
                    prev.CpuTime,
                    proc.TotalProcessorTime.Value,
                    elapsed,
                    logicalCores);
            }

            items.Add(new HostProcessItem
            {
                Pid = proc.Pid,
                Name = proc.Name,
                WorkingSetBytes = Math.Max(0L, proc.WorkingSetBytes),
                CpuPercent = cpuPercent,
                TotalProcessorTimeSeconds = proc.TotalProcessorTime.HasValue
                    ? Math.Round(Math.Max(0.0, proc.TotalProcessorTime.Value.TotalSeconds), 2)
                    : null,
                StartedAtUtc = proc.StartedAtUtc,
                IsCurrentProcess = proc.Pid == snapshot.CurrentProcessId,
            });
        }

        var topByMemory = HostMetricsCalculator.SelectTopProcesses(items, topN, "memory");
        var topByCpu = HostMetricsCalculator.SelectTopProcesses(items, topN, "cpu");
        var primary = string.Equals(sortBy, "cpu", StringComparison.OrdinalIgnoreCase)
            ? topByCpu
            : topByMemory;

        return new HostProcessMetrics
        {
            Available = true,
            TotalProcessCount = snapshot.TotalProcessCount,
            SampledProcessCount = items.Count,
            TopN = topN,
            SortBy = sortBy,
            CurrentProcessId = snapshot.CurrentProcessId,
            TopProcesses = primary,
            TopByMemory = topByMemory,
            TopByCpu = topByCpu,
            UnavailableReason = null,
        };
    }

    private static T SafeCall<T>(Func<T> action, T fallback)
    {
        try
        {
            return action();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return fallback;
        }
    }

    private sealed record SampleBaseline(
        DateTimeOffset CapturedAtUtc,
        SystemCpuSampleResult SystemCpu,
        ProcessCpuReading CurrentProcess,
        IReadOnlyDictionary<int, (string Name, TimeSpan CpuTime)> ProcessCpuTimes);
}

/// <summary>
/// 纯函数指标计算、排序与脱敏工具类（供业务服务与单元测试直接复用）。
/// </summary>
public static partial class HostMetricsCalculator
{
    public static string NormalizeSortBy(string? sortBy) =>
        string.Equals(sortBy?.Trim(), "cpu", StringComparison.OrdinalIgnoreCase) ? "cpu" : "memory";

    /// <summary>
    /// 基于两次累计 tick 计算整机 CPU 占用率（0..100，保留 1 位小数）。
    /// Windows GetSystemTimes 中 kernelTime 已包含 idleTime，因此 totalTicks = kernel + user。
    /// </summary>
    public static double? ComputeCpuUsagePercent(
        ulong prevIdleTicks,
        ulong prevTotalTicks,
        ulong currIdleTicks,
        ulong currTotalTicks)
    {
        if (currTotalTicks <= prevTotalTicks)
            return null;

        var deltaTotal = currTotalTicks - prevTotalTicks;
        var deltaIdle = currIdleTicks >= prevIdleTicks ? currIdleTicks - prevIdleTicks : 0UL;
        var deltaBusy = deltaTotal > deltaIdle ? deltaTotal - deltaIdle : 0UL;
        var percent = deltaBusy * 100.0 / deltaTotal;
        return Math.Round(Math.Clamp(percent, 0.0, 100.0), 1);
    }

    /// <summary>
    /// 计算单个进程在指定时间窗内占整机逻辑核的 CPU 百分比（0..100，保留 1 位小数）。
    /// </summary>
    public static double? ComputeProcessCpuPercent(
        TimeSpan prevCpuTime,
        TimeSpan currCpuTime,
        TimeSpan elapsed,
        int logicalProcessorCount)
    {
        if (elapsed <= TimeSpan.Zero || logicalProcessorCount <= 0)
            return null;

        var deltaCpuMs = (currCpuTime - prevCpuTime).TotalMilliseconds;
        if (deltaCpuMs < 0)
            return null;

        var denominator = elapsed.TotalMilliseconds * logicalProcessorCount;
        if (denominator <= 0)
            return null;

        var percent = deltaCpuMs / denominator * 100.0;
        return Math.Round(Math.Clamp(percent, 0.0, 100.0), 1);
    }

    /// <summary>
    /// 评估单个磁盘驱动器的已用/可用空间及低空间告警。
    /// </summary>
    public static DiskSpaceEvaluation EvaluateDiskSpace(
        long totalBytes,
        long freeBytes,
        double lowPercentThreshold,
        long lowFreeBytesThreshold)
    {
        var safeTotal = Math.Max(1L, totalBytes);
        var safeFree = Math.Clamp(freeBytes, 0L, safeTotal);
        var used = safeTotal - safeFree;
        var usedPercent = Math.Round(Math.Clamp(used * 100.0 / safeTotal, 0.0, 100.0), 1);
        var freePercent = Math.Round(Math.Clamp(safeFree * 100.0 / safeTotal, 0.0, 100.0), 1);

        var lowByPercent = freePercent < lowPercentThreshold;
        var lowByBytes = safeFree < lowFreeBytesThreshold;
        var isLow = lowByPercent || lowByBytes;
        var alertReason = (lowByPercent, lowByBytes) switch
        {
            (true, true) => "low-free-percent-and-bytes",
            (true, false) => "low-free-percent",
            (false, true) => "low-free-bytes",
            _ => null,
        };

        return new DiskSpaceEvaluation(safeFree, used, usedPercent, freePercent, isLow, alertReason);
    }

    /// <summary>
    /// 稳定排序并截取 Top N 进程。
    /// </summary>
    public static IReadOnlyList<HostProcessItem> SelectTopProcesses(
        IReadOnlyList<HostProcessItem> items,
        int topN,
        string sortBy)
    {
        var count = Math.Clamp(topN, 1, HostMetricsQuery.MaxTopN);
        var normalized = NormalizeSortBy(sortBy);

        if (normalized == "cpu")
        {
            return items
                .OrderByDescending(p => p.CpuPercent ?? -1.0)
                .ThenByDescending(p => p.TotalProcessorTimeSeconds ?? -1.0)
                .ThenByDescending(p => p.WorkingSetBytes)
                .ThenBy(p => p.Pid)
                .Take(count)
                .ToList();
        }

        return items
            .OrderByDescending(p => p.WorkingSetBytes)
            .ThenByDescending(p => p.CpuPercent ?? -1.0)
            .ThenBy(p => p.Pid)
            .Take(count)
            .ToList();
    }

    /// <summary>
    /// 解析 Linux /proc/stat 首行 `cpu ...` 累计 jiffies。
    /// </summary>
    public static bool TryParseLinuxProcStat(string content, out ulong idleTicks, out ulong totalTicks)
    {
        idleTicks = 0;
        totalTicks = 0;
        if (string.IsNullOrWhiteSpace(content))
            return false;

        using var reader = new StringReader(content);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (!line.StartsWith("cpu ", StringComparison.Ordinal))
                continue;

            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 5)
                return false;

            ulong sum = 0;
            ulong idle = 0;
            for (var i = 1; i < parts.Length; i++)
            {
                if (!ulong.TryParse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var val))
                    return false;
                sum += val;
                // index 4 = idle, index 5 = iowait
                if (i is 4 or 5)
                    idle += val;
            }

            if (sum == 0)
                return false;

            idleTicks = idle;
            totalTicks = sum;
            return true;
        }

        return false;
    }

    /// <summary>
    /// 解析 Linux /proc/meminfo 中的 MemTotal / MemAvailable（缺失 MemAvailable 时回退 MemFree + Buffers + Cached）。
    /// </summary>
    public static bool TryParseLinuxMemInfo(string content, out long totalBytes, out long availableBytes)
    {
        totalBytes = 0;
        availableBytes = 0;
        if (string.IsNullOrWhiteSpace(content))
            return false;

        long? memTotalKb = null;
        long? memAvailableKb = null;
        long? memFreeKb = null;
        long? buffersKb = null;
        long? cachedKb = null;

        using var reader = new StringReader(content);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var colonIndex = line.IndexOf(':');
            if (colonIndex <= 0)
                continue;

            var key = line[..colonIndex].Trim();
            var valuePart = line[(colonIndex + 1)..].Trim();
            var firstToken = valuePart.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (firstToken is null || !long.TryParse(firstToken, NumberStyles.Integer, CultureInfo.InvariantCulture, out var kb))
                continue;

            switch (key)
            {
                case "MemTotal": memTotalKb = kb; break;
                case "MemAvailable": memAvailableKb = kb; break;
                case "MemFree": memFreeKb = kb; break;
                case "Buffers": buffersKb = kb; break;
                case "Cached": cachedKb = kb; break;
            }
        }

        if (!memTotalKb.HasValue || memTotalKb.Value <= 0)
            return false;

        var effectiveAvailKb = memAvailableKb
            ?? ((memFreeKb ?? 0) + (buffersKb ?? 0) + (cachedKb ?? 0));

        totalBytes = memTotalKb.Value * 1024L;
        availableBytes = Math.Clamp(effectiveAvailKb * 1024L, 0L, totalBytes);
        return true;
    }

    /// <summary>
    /// 命令行脱敏工具：若未来任何扩展需要展示进程命令行，先擦除潜在凭据/令牌/密码参数。
    /// </summary>
    public static string? RedactCommandLine(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
            return null;

        var redacted = KeyValueSecretRegex().Replace(commandLine, "$1***");
        redacted = FlagSecretRegex().Replace(redacted, "$1 ***");
        redacted = BearerSecretRegex().Replace(redacted, "$1***");
        return redacted;
    }

    [GeneratedRegex(
        @"(?i)(\b(?:api[_-]?key|token|secret|password|passwd|pwd|access[_-]?key|auth|connectionstring)\s*[=:]\s*)(""[^""]*""|'[^']*'|\S+)",
        RegexOptions.CultureInvariant)]
    private static partial Regex KeyValueSecretRegex();

    [GeneratedRegex(
        @"(?i)(--?(?:api[_-]?key|token|secret|password|passwd|pwd|access[_-]?key|auth))\s+(""[^""]*""|'[^']*'|\S+)",
        RegexOptions.CultureInvariant)]
    private static partial Regex FlagSecretRegex();

    [GeneratedRegex(
        @"(?i)(\bBearer\s+)\S+",
        RegexOptions.CultureInvariant)]
    private static partial Regex BearerSecretRegex();
}

public sealed record DiskSpaceEvaluation(
    long FreeBytes,
    long UsedBytes,
    double UsedPercent,
    double FreePercent,
    bool IsLowSpace,
    string? AlertReason);

/// <summary>
/// 真实操作系统的指标探针实现：Windows 优先使用 kernel32 原生 API，Linux 使用 /proc，其余平台优雅降级。
/// </summary>
internal sealed class DefaultHostMetricsProvider : IHostMetricsProvider
{
    private static readonly HashSet<string> IgnoredVirtualFileSystems = new(StringComparer.OrdinalIgnoreCase)
    {
        "tmpfs", "devtmpfs", "squashfs", "overlay", "proc", "sysfs", "cgroup", "cgroup2", "devpts", "mqueue", "hugetlbfs",
    };

    public DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow;

    public int GetLogicalProcessorCount() => Math.Max(1, Environment.ProcessorCount);

    public HostPlatformInfo ReadPlatformInfo()
    {
        long? uptimeSeconds = null;
        try
        {
            var tickMs = Environment.TickCount64;
            if (tickMs >= 0)
            {
                uptimeSeconds = tickMs / 1000;
            }
        }
        catch
        {
            uptimeSeconds = null;
        }

        return new HostPlatformInfo
        {
            OsDescription = RuntimeInformation.OSDescription,
            OsArchitecture = RuntimeInformation.OSArchitecture.ToString(),
            ProcessArchitecture = RuntimeInformation.ProcessArchitecture.ToString(),
            FrameworkDescription = RuntimeInformation.FrameworkDescription,
            LogicalProcessorCount = GetLogicalProcessorCount(),
            UptimeSeconds = uptimeSeconds,
        };
    }

    public SystemCpuSampleResult TryReadSystemCpuSample()
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                if (GetSystemTimes(out var idle, out var kernel, out var user))
                {
                    var idleTicks = idle.ToUInt64();
                    var totalTicks = kernel.ToUInt64() + user.ToUInt64();
                    return new SystemCpuSampleResult(
                        true,
                        new SystemCpuCounters(idleTicks, totalTicks, "windows-get-system-times"),
                        "windows-get-system-times");
                }

                var errorCode = Marshal.GetLastWin32Error();
                return new SystemCpuSampleResult(
                    false,
                    null,
                    "unavailable",
                    $"GetSystemTimes failed with Win32 error {errorCode}.");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return new SystemCpuSampleResult(
                    false,
                    null,
                    "unavailable",
                    $"Windows CPU probe failed: {ex.GetType().Name}.");
            }
        }

        if (OperatingSystem.IsLinux())
        {
            try
            {
                const string procStatPath = "/proc/stat";
                if (File.Exists(procStatPath))
                {
                    var content = File.ReadAllText(procStatPath);
                    if (HostMetricsCalculator.TryParseLinuxProcStat(content, out var idle, out var total))
                    {
                        return new SystemCpuSampleResult(
                            true,
                            new SystemCpuCounters(idle, total, "linux-proc-stat"),
                            "linux-proc-stat");
                    }
                }

                return new SystemCpuSampleResult(
                    false,
                    null,
                    "unavailable",
                    "Unable to parse /proc/stat for system CPU usage.");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return new SystemCpuSampleResult(
                    false,
                    null,
                    "unavailable",
                    $"Linux /proc/stat probe failed: {ex.GetType().Name}.");
            }
        }

        return new SystemCpuSampleResult(
            false,
            null,
            "unavailable",
            $"System CPU probe is not supported on {RuntimeInformation.OSDescription}.");
    }

    public double? TryReadLoadAverage1m()
    {
        if (!OperatingSystem.IsLinux())
            return null;

        try
        {
            const string path = "/proc/loadavg";
            if (!File.Exists(path))
                return null;

            var text = File.ReadAllText(path);
            var first = text.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            return first is not null && double.TryParse(first, NumberStyles.Float, CultureInfo.InvariantCulture, out var val)
                ? Math.Round(val, 2)
                : null;
        }
        catch
        {
            return null;
        }
    }

    public ProcessCpuReading TryReadCurrentProcessCpu()
    {
        using var proc = Process.GetCurrentProcess();
        TimeSpan? totalCpu = null;
        long workingSet = 0;
        long? privateMemory = null;

        try { totalCpu = proc.TotalProcessorTime; } catch { /* ignore */ }
        try { workingSet = proc.WorkingSet64; } catch { /* ignore */ }
        try { privateMemory = proc.PrivateMemorySize64; } catch { /* ignore */ }

        return new ProcessCpuReading(proc.Id, totalCpu, Math.Max(0L, workingSet), privateMemory);
    }

    public MemorySampleResult TryReadMemory()
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                var status = new MemoryStatusEx
                {
                    dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>(),
                };
                if (GlobalMemoryStatusEx(ref status) && status.ullTotalPhys > 0)
                {
                    var total = (long)Math.Min(status.ullTotalPhys, (ulong)long.MaxValue);
                    var avail = (long)Math.Min(status.ullAvailPhys, (ulong)long.MaxValue);
                    return new MemorySampleResult(true, total, avail, "windows-global-memory-status");
                }

                var errorCode = Marshal.GetLastWin32Error();
                return new MemorySampleResult(
                    false,
                    null,
                    null,
                    "unavailable",
                    $"GlobalMemoryStatusEx failed with Win32 error {errorCode}.");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return new MemorySampleResult(
                    false,
                    null,
                    null,
                    "unavailable",
                    $"Windows memory probe failed: {ex.GetType().Name}.");
            }
        }

        if (OperatingSystem.IsLinux())
        {
            try
            {
                const string memInfoPath = "/proc/meminfo";
                if (File.Exists(memInfoPath))
                {
                    var content = File.ReadAllText(memInfoPath);
                    if (HostMetricsCalculator.TryParseLinuxMemInfo(content, out var total, out var avail))
                    {
                        return new MemorySampleResult(true, total, avail, "linux-proc-meminfo");
                    }
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return new MemorySampleResult(
                    false,
                    null,
                    null,
                    "unavailable",
                    $"Linux /proc/meminfo probe failed: {ex.GetType().Name}.");
            }
        }

        // 非 Windows/Linux 或读取失败时尝试 GC.GetGCMemoryInfo 兜底总量，并诚实标注可用内存不可知。
        try
        {
            var gcInfo = GC.GetGCMemoryInfo();
            if (gcInfo.TotalAvailableMemoryBytes > 0)
            {
                return new MemorySampleResult(
                    false,
                    gcInfo.TotalAvailableMemoryBytes,
                    null,
                    "gc-fallback",
                    "Physical available memory probe is unavailable on this platform.");
            }
        }
        catch
        {
            // ignore
        }

        return new MemorySampleResult(
            false,
            null,
            null,
            "unavailable",
            $"Physical memory probe is not supported on {RuntimeInformation.OSDescription}.");
    }

    public DiskSampleResult TryReadDisks()
    {
        var drives = new List<RawDiskDrive>();
        var warnings = new List<string>();

        DriveInfo[] allDrives;
        try
        {
            allDrives = DriveInfo.GetDrives();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new DiskSampleResult(false, [], [], $"DriveInfo.GetDrives failed: {ex.GetType().Name}.");
        }

        foreach (var drive in allDrives)
        {
            try
            {
                if (!drive.IsReady)
                    continue;

                if (drive.DriveType is DriveType.CDRom or DriveType.NoRootDirectory)
                    continue;

                var format = TryRead(() => drive.DriveFormat);
                if (!OperatingSystem.IsWindows()
                    && !string.IsNullOrWhiteSpace(format)
                    && IgnoredVirtualFileSystems.Contains(format))
                {
                    continue;
                }

                var total = drive.TotalSize;
                if (total <= 0)
                    continue;

                var free = drive.AvailableFreeSpace;
                var label = TryRead(() => drive.VolumeLabel);

                drives.Add(new RawDiskDrive(
                    drive.Name,
                    label,
                    format,
                    drive.DriveType.ToString(),
                    total,
                    free));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                warnings.Add($"Skipped drive '{drive.Name}': {ex.GetType().Name}.");
            }
        }

        return new DiskSampleResult(true, drives, warnings);
    }

    public ProcessSnapshotResult TryReadProcesses()
    {
        var currentPid = Environment.ProcessId;
        var warnings = new List<string>();
        Process[] processes;

        try
        {
            processes = Process.GetProcesses();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new ProcessSnapshotResult(
                false,
                currentPid,
                0,
                [],
                [],
                $"Process.GetProcesses failed: {ex.GetType().Name}.");
        }

        var samples = new List<RawProcessSample>(processes.Length);
        var inaccessibleCount = 0;

        try
        {
            foreach (var proc in processes)
            {
                try
                {
                    var pid = proc.Id;
                    var name = SafeReadProcessName(proc);
                    var workingSet = SafeReadWorkingSet(proc);
                    var cpuTime = SafeReadTotalProcessorTime(proc, ref inaccessibleCount);
                    var startUtc = SafeReadStartTimeUtc(proc);

                    // 安全约定：绝不采集进程命令行与环境变量，防止泄露令牌或凭据。
                    samples.Add(new RawProcessSample(pid, name, workingSet, cpuTime, startUtc));
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
                {
                    inaccessibleCount++;
                }
            }
        }
        finally
        {
            foreach (var proc in processes)
            {
                try { proc.Dispose(); } catch { /* ignore */ }
            }
        }

        if (inaccessibleCount > 0)
        {
            warnings.Add($"{inaccessibleCount} process(es) had restricted CPU/metadata access due to OS permissions.");
        }

        return new ProcessSnapshotResult(true, currentPid, processes.Length, samples, warnings);
    }

    private static string SafeReadProcessName(Process proc)
    {
        try
        {
            return string.IsNullOrWhiteSpace(proc.ProcessName) ? $"pid-{proc.Id}" : proc.ProcessName;
        }
        catch
        {
            return $"pid-{proc.Id}";
        }
    }

    private static long SafeReadWorkingSet(Process proc)
    {
        try
        {
            return Math.Max(0L, proc.WorkingSet64);
        }
        catch
        {
            return 0L;
        }
    }

    private static TimeSpan? SafeReadTotalProcessorTime(Process proc, ref int inaccessibleCount)
    {
        try
        {
            return proc.TotalProcessorTime;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
        {
            inaccessibleCount++;
            return null;
        }
    }

    private static string? SafeReadStartTimeUtc(Process proc)
    {
        try
        {
            return proc.StartTime.ToUniversalTime().ToString("O");
        }
        catch
        {
            return null;
        }
    }

    private static T? TryRead<T>(Func<T> getter) where T : class
    {
        try { return getter(); } catch { return null; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint LowDateTime;
        public uint HighDateTime;

        public ulong ToUInt64() => ((ulong)HighDateTime << 32) | LowDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(
        out FileTime lpIdleTime,
        out FileTime lpKernelTime,
        out FileTime lpUserTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);
}
