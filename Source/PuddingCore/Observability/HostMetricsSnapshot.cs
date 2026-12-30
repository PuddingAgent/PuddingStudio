namespace PuddingCode.Observability;

/// <summary>
/// 本机环境性能指标采集服务契约（CPU / 内存 / 磁盘 / 进程 Top N）。
/// <para>
/// 设计原则：
/// 1) Windows 优先（直接走 kernel32 原生 API，不依赖易损坏的 PerformanceCounter 注册表）；
/// 2) Linux 走 /proc 兜底，其余平台或探针失败一律优雅降级（标记 Available=false + UnavailableReason，绝不抛 500）；
/// 3) 安全红线：不采集也不输出环境变量、凭据、令牌或完整命令行。
/// </para>
/// </summary>
public interface IHostMetricsService
{
    Task<HostMetricsSnapshot> CollectAsync(
        HostMetricsQuery? query = null,
        CancellationToken ct = default);
}

/// <summary>
/// 本机性能指标查询参数。
/// </summary>
public sealed record HostMetricsQuery
{
    public const int DefaultTopN = 10;
    public const int MaxTopN = 50;
    public const double DefaultDiskLowPercentThreshold = 10.0;
    public const long DefaultDiskLowFreeBytesThreshold = 5L * 1024 * 1024 * 1024; // 5 GiB

    /// <summary>返回的 Top 进程数量（自动夹到 1..50）。</summary>
    public int TopN { get; init; } = DefaultTopN;

    /// <summary>主排序维度：memory（默认）或 cpu。</summary>
    public string? SortBy { get; init; } = "memory";

    public static string NormalizeSortBy(string? sortBy) =>
        string.Equals(sortBy?.Trim(), "cpu", StringComparison.OrdinalIgnoreCase) ? "cpu" : "memory";

    /// <summary>磁盘低空间百分比阈值（剩余百分比低于该值触发告警，默认 10%）。</summary>
    public double DiskLowPercentThreshold { get; init; } = DefaultDiskLowPercentThreshold;

    /// <summary>磁盘低空间绝对字节阈值（剩余空间低于该值触发告警，默认 5 GiB）。</summary>
    public long DiskLowFreeBytesThreshold { get; init; } = DefaultDiskLowFreeBytesThreshold;
}

/// <summary>
/// 本机环境性能快照（Tool 与 HTTP 端点共用统一结构）。
/// </summary>
public sealed record HostMetricsSnapshot
{
    public required string CollectedAtUtc { get; init; }
    public required HostPlatformInfo Platform { get; init; }
    public required HostCpuMetrics Cpu { get; init; }
    public required HostMemoryMetrics Memory { get; init; }
    public required HostDiskMetrics Disks { get; init; }
    public required HostProcessMetrics Processes { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

public sealed record HostPlatformInfo
{
    public required string OsDescription { get; init; }
    public required string OsArchitecture { get; init; }
    public required string ProcessArchitecture { get; init; }
    public required string FrameworkDescription { get; init; }
    public required int LogicalProcessorCount { get; init; }
    public long? UptimeSeconds { get; init; }
}

public sealed record HostCpuMetrics
{
    public required bool Available { get; init; }
    public double? SystemUsagePercent { get; init; }
    public double? ProcessUsagePercent { get; init; }
    public required int LogicalProcessorCount { get; init; }
    public double? LoadAverage1m { get; init; }
    public required string Source { get; init; }
    public string? UnavailableReason { get; init; }
}

public sealed record ManagedMemorySample(
    long LastGcIndex, int LastGcGeneration, long HeapAfterGcBytes, long FragmentedAfterGcBytes,
    long CommittedAfterGcBytes, long LargeObjectHeapAfterGcBytes, long EstimatedLiveBytes,
    long TotalAllocatedBytes, int Gen0Collections, int Gen1Collections, int Gen2Collections);

public sealed record HostMemoryMetrics
{
    public ManagedMemorySample? Managed { get; init; }
    public required bool Available { get; init; }
    public long? TotalBytes { get; init; }
    public long? AvailableBytes { get; init; }
    public long? UsedBytes { get; init; }
    public double? UsedPercent { get; init; }
    public required long ProcessWorkingSetBytes { get; init; }
    public long? ProcessPrivateMemoryBytes { get; init; }
    public required string Source { get; init; }
    public string? UnavailableReason { get; init; }
}

public sealed record HostDiskMetrics
{
    public required bool Available { get; init; }
    public IReadOnlyList<HostDiskDriveInfo> Drives { get; init; } = [];
    public int LowSpaceCount { get; init; }
    public double LowPercentThreshold { get; init; }
    public long LowFreeBytesThreshold { get; init; }
    public string? UnavailableReason { get; init; }
}

public sealed record HostDiskDriveInfo
{
    public required string Name { get; init; }
    public string? VolumeLabel { get; init; }
    public string? DriveFormat { get; init; }
    public required string DriveType { get; init; }
    public required long TotalBytes { get; init; }
    public required long FreeBytes { get; init; }
    public required long UsedBytes { get; init; }
    public required double UsedPercent { get; init; }
    public required double FreePercent { get; init; }
    public required bool IsLowSpace { get; init; }
    public string? AlertReason { get; init; }
}

public sealed record HostProcessMetrics
{
    public required bool Available { get; init; }
    public int TotalProcessCount { get; init; }
    public int SampledProcessCount { get; init; }
    public int TopN { get; init; }
    public required string SortBy { get; init; }
    public int CurrentProcessId { get; init; }
    public IReadOnlyList<HostProcessItem> TopProcesses { get; init; } = [];
    public IReadOnlyList<HostProcessItem> TopByMemory { get; init; } = [];
    public IReadOnlyList<HostProcessItem> TopByCpu { get; init; } = [];
    public string? UnavailableReason { get; init; }
}

public sealed record HostProcessItem
{
    public required int Pid { get; init; }
    public required string Name { get; init; }
    public required long WorkingSetBytes { get; init; }
    public double? CpuPercent { get; init; }
    public double? TotalProcessorTimeSeconds { get; init; }
    public string? StartedAtUtc { get; init; }
    public required bool IsCurrentProcess { get; init; }
}
