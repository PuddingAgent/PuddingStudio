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
