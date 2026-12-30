using PuddingExecution.Contracts;
using PuddingNode.Broker;
using Wire = PuddingNode.Protocol.V1;

namespace PuddingNode.Control;

public sealed record NodeMetricsView(long? DiskFreeBytes, long? DiskTotalBytes, long? RootDiskFreeBytes,
    long? RootDiskTotalBytes, long? MemAvailableBytes, long? MemTotalBytes, double? CpuPercent,
    uint? CpuCores, string? DaemonVersion)
{
    internal static NodeMetricsView? From(Wire.NodeMetrics? m)
    {
        if (m == null) return null;
        static long? Available(bool present, long value, long total) =>
            present && value >= 0 && (total == 0 || value <= total) ? value : null;

        return new(Available(m.HasDiskFreeBytes, m.DiskFreeBytes, m.DiskTotalBytes),
            m.DiskTotalBytes > 0 ? m.DiskTotalBytes : null,
            Available(m.HasRootDiskFreeBytes, m.RootDiskFreeBytes, m.RootDiskTotalBytes),
            m.RootDiskTotalBytes > 0 ? m.RootDiskTotalBytes : null,
            Available(m.HasMemAvailableBytes, m.MemAvailableBytes, m.MemTotalBytes),
            m.MemTotalBytes > 0 ? m.MemTotalBytes : null,
            m.HasCpuPercent && m.CpuPercent is >= 0 and <= 100 ? m.CpuPercent : null,
            m.CpuCores is > 0 and <= 65536 ? m.CpuCores : null,
            NodeRegistration.IsDisplayFact("daemon.version", m.DaemonVersion) ? m.DaemonVersion : null);
    }
}

public sealed record HeartbeatSample(DateTimeOffset At, ulong Generation, int? RttMs, NodeMetricsView? Metrics);
public sealed class ReprobeLimitedException() : InvalidOperationException("该节点正在探测或刚刚完成探测，请稍后再试。");

public sealed partial class NodeControl
{
    private sealed class Telemetry
    {
        public string Workspace = "";
        public NodeState State;
        public long? LastDiskAlert;
        public Queue<HeartbeatSample> History { get; } = new(60);
        public long? LastRequest;
        public PendingProbe? Pending;
    }

    private sealed record PendingProbe(NodeConnection Link, ulong Seq)
    {
        public TaskCompletionSource<Dictionary<string, string>> Result { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // Per registered node, so reconnecting cannot bypass the cooldown. Access under _gate.
    private readonly Dictionary<NodeId, Telemetry> _telemetry = [];
    private ulong _nextProbe;

    private Telemetry TelemetryFor(NodeId id)
    {
        if (!_telemetry.TryGetValue(id, out var data)) _telemetry[id] = data = new();
        return data;
    }

    private void RecordHeartbeat(NodeConnection link, Wire.Heartbeat beat, DateTimeOffset at)
    {
        var history = TelemetryFor(link.Id).History;
        if (history.Count == 60) history.Dequeue();
        var metrics = NodeMetricsView.From(beat.Metrics);
        history.Enqueue(new(at, link.Generation, link.RttMs, metrics));
        ObserveHeartbeat(link.Id, metrics, at);
    }

    private NodeConnection ProbeTarget(string workspace, NodeId id)
    {
        if (Require(workspace, id).Revoked || !_links.TryGetValue(id, out var link) || link.Closed.IsCancellationRequested)
            throw new NodeUnavailableException("节点未连接，请等待节点上线后重试。");
        if (!link.SupportsProbes)
            throw new NodeUnavailableException("请先更新工作节点程序再重试。");
        return link;
    }

    public async Task<int> PingAsync(string workspace, NodeId id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Task<int?>? pending;
        lock (_gate) pending = _broker.Ping(ProbeTarget(workspace, id));
        if (pending == null) throw new NodeUnavailableException("暂时无法发送延迟检测，请稍后重试。");
        return await pending.WaitAsync(ct) ?? throw new NodeUnavailableException("节点未响应延迟检测，请检查连接后重试。");
    }

    public async Task<Dictionary<string, string>> ReprobeAsync(string workspace, NodeId id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        PendingProbe request;
        Telemetry data;
        lock (_gate)
        {
            var link = ProbeTarget(workspace, id);
            data = TelemetryFor(id);
            if (data.Pending != null || data.LastRequest is long last && _clock.GetElapsedTime(last) < TimeSpan.FromSeconds(30))
                throw new ReprobeLimitedException();
            request = new(link, ++_nextProbe);
            if (!_broker.Reprobe(link, request.Seq))
                throw new NodeUnavailableException("暂时无法发送能力探测，请稍后重试。");
            data.Pending = request;
            data.LastRequest = _clock.GetTimestamp();
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, request.Link.Closed);
        try
        {
            // The agent probes in bounded batches, with a five second limit per executable.
            return await request.Result.Task.WaitAsync(TimeSpan.FromSeconds(40), _clock, stop.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new NodeUnavailableException("节点连接已断开，请重新连接后再试。");
        }
        finally
        {
            lock (_gate) data.Pending = null;
        }
    }

    private bool ApplySnapshot(NodeConnection link, Wire.CapabilitiesSnapshot snapshot)
    {
        var request = _telemetry.GetValueOrDefault(link.Id)?.Pending;
        if (request == null || request.Link != link || request.Seq != snapshot.Seq || request.Result.Task.IsCompleted)
            return true; // Late or unsolicited response, no changes.
        if (!_broker.RefreshCapabilities(link, snapshot)) return false;
        var facts = snapshot.Facts.Where(f => NodeRegistration.IsDisplayFact(f.Key, f.Value))
            .ToDictionary(f => f.Key, f => f.Value);
        _registry.UpdateFacts(link.Id, facts);
        foreach (var key in link.ProbeKeys) facts[key] = "true";
        request.Result.TrySetResult(facts);
        return true;
    }
}
