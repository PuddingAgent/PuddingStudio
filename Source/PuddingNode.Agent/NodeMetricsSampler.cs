using System.Runtime.InteropServices;
using PuddingNode.Protocol.V1;

namespace PuddingNode.Agent;

/// <summary>Single heartbeat writer. Sample the host, never the daemon's process or managed heap.</summary>
internal sealed class NodeMetricsSampler(string directory, TimeProvider clock)
{
    internal static readonly string Version = typeof(NodeEngine).Assembly.GetName().Version!.ToString();
    private (ulong Idle, ulong Total)? _previous = CpuTimes();
    private long _sampled;
    private NodeMetrics? _cached;

    public NodeMetrics Snapshot()
    {
        if (_cached != null && clock.GetElapsedTime(_sampled) < TimeSpan.FromSeconds(30))
            return _cached.Clone();

        var metrics = new NodeMetrics { DaemonVersion = Version, CpuCores = (uint)Environment.ProcessorCount };
        if (Volume(directory) is { } data)
            (metrics.DiskFreeBytes, metrics.DiskTotalBytes) = data;
        if (Volume(OperatingSystem.IsWindows() ? Environment.SystemDirectory : "/") is { } root)
            (metrics.RootDiskFreeBytes, metrics.RootDiskTotalBytes) = root;
        if (Memory() is { } memory)
            (metrics.MemAvailableBytes, metrics.MemTotalBytes) = memory;
        var current = CpuTimes();
        if (_previous is { } before && current is { } after && after.Total > before.Total && after.Idle >= before.Idle)
            metrics.CpuPercent = Math.Clamp(100d * (1 - (double)(after.Idle - before.Idle) / (after.Total - before.Total)), 0, 100);
        _previous = current;
        _sampled = clock.GetTimestamp();
        _cached = metrics;
        return metrics.Clone();
    }

    internal static (long Free, long Total)? Volume(string directory)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                // Probe the directory itself so a volume mounted inside a drive is counted correctly.
                return GetDiskFreeSpaceEx(Path.TrimEndingDirectorySeparator(directory) + Path.DirectorySeparatorChar,
                    out long free, out long total, out _) ? (free, total) : null;
            }
            // Unix DriveInfo calls statvfs on this path, including nested mounts and symlink ancestors.
            var drive = new DriveInfo(directory);
            return (drive.AvailableFreeSpace, drive.TotalSize);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    private static (long Available, long Total)? Memory()
    {
        if (OperatingSystem.IsWindows())
        {
            var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
            return GlobalMemoryStatusEx(ref status) ? (status.AvailablePhysical, status.TotalPhysical) : null;
        }
        try
        {
            long? available = null, total = null;
            foreach (var line in File.ReadLines("/proc/meminfo"))
            {
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length != 3 || parts[2] != "kB" || !long.TryParse(parts[1], out var kb)) continue;
                if (parts[0] == "MemAvailable:") available = kb * 1024;
                if (parts[0] == "MemTotal:") total = kb * 1024;
                if (available.HasValue && total.HasValue) return (available.Value, total.Value);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return null;
    }

    private static (ulong Idle, ulong Total)? CpuTimes()
    {
        if (OperatingSystem.IsWindows())
            return GetSystemTimes(out var idle, out var kernel, out var user) ? (idle, kernel + user) : null;
        try
        {
            return ParseCpuTimes(File.ReadLines("/proc/stat").FirstOrDefault());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static (ulong Idle, ulong Total)? ParseCpuTimes(string? line)
    {
        var fields = line?.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields == null || fields.Length < 5 || fields[0] != "cpu") return null;
        ulong idle = 0, total = 0;
        // guest and guest_nice are already counted in user and nice.
        for (int i = 1; i <= 8 && i < fields.Length; ++i)
        {
            if (!ulong.TryParse(fields[i], out var ticks)) return null;
            total += ticks;
            if (i is 4 or 5) idle += ticks;
        }
        return (idle, total);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, Load;
        public long TotalPhysical, AvailablePhysical, TotalPage, AvailablePage, TotalVirtual, AvailableVirtual, Extended;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetDiskFreeSpaceEx(string path, out long available, out long total, out long free);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);
}
