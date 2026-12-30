using System.Threading.Channels;
using PuddingExecution.Contracts;

namespace PuddingNode.Control;

public sealed record NodeHealthEvent(string Type, string NodeId, string State, DateTimeOffset At,
    bool DataDiskLow = false, bool RootDiskLow = false);

public sealed class NodeEventSubscription : IDisposable
{
    private readonly Action _unsubscribe;
    public ChannelReader<NodeHealthEvent> Reader { get; }

    internal NodeEventSubscription(ChannelReader<NodeHealthEvent> reader, Action unsubscribe) =>
        (Reader, _unsubscribe) = (reader, unsubscribe);

    public void Dispose() => _unsubscribe();
}

public sealed partial class NodeControl
{
    private readonly Dictionary<ChannelWriter<NodeHealthEvent>, string> _subscribers = [];
    private ITimer? _stateTimer;

    public NodeEventSubscription Subscribe(string workspace)
    {
        var channel = Channel.CreateBounded<NodeHealthEvent>(new BoundedChannelOptions(128)
        {
            SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest
        });
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            // Broker may have advanced without a heartbeat while nobody was watching.
            if (_stateTimer == null)
            {
                RefreshLinkStates();
                _stateTimer = _clock.CreateTimer(_ => RefreshLinkStates(), null,
                    TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
            }
            _subscribers.Add(channel.Writer, workspace);
        }
        return new(channel.Reader, () =>
        {
            lock (_gate)
            {
                _subscribers.Remove(channel.Writer);
                channel.Writer.TryComplete();
                if (_subscribers.Count == 0)
                {
                    _stateTimer?.Dispose();
                    _stateTimer = null;
                }
            }
        });
    }

    // Sweep is owned by Broker. Observe only live links, without database scans or callbacks under its lock.
    private void RefreshLinkStates()
    {
        lock (_gate)
            foreach (var id in _links.Keys) ObserveLink(id);
    }

    private void ObserveLink(NodeId id)
    {
        var data = _telemetry[id];
        if (data.State is not (NodeState.Draining or NodeState.Revoked))
            ObserveState(id, data.Workspace, _broker.StateOf(id));
    }

    private void ObserveState(NodeId id, string workspace, NodeState state)
    {
        var data = TelemetryFor(id);
        data.Workspace = workspace;
        if (data.State == state) return;
        data.State = state;
        Publish(workspace, new("node.state_changed", id.ToString(), state.ToString(), Now));
    }

    private void ObserveHeartbeat(NodeId id, NodeMetricsView? metrics, DateTimeOffset at)
    {
        if (_subscribers.Count == 0) return;
        ObserveLink(id);
        const long threshold = 1L << 30;
        bool disk = metrics?.DiskFreeBytes < threshold, root = metrics?.RootDiskFreeBytes < threshold;
        if (!disk && !root) return;
        var data = _telemetry[id];
        if (data.LastDiskAlert is long last && _clock.GetElapsedTime(last) < TimeSpan.FromMinutes(5)) return;
        if (Publish(data.Workspace, new("node.disk_low", id.ToString(), data.State.ToString(), at, disk, root)))
            data.LastDiskAlert = _clock.GetTimestamp();
    }

    private bool Publish(string workspace, NodeHealthEvent message)
    {
        bool delivered = false;
        foreach (var (writer, target) in _subscribers)
            if (target == workspace) delivered |= writer.TryWrite(message);
        return delivered;
    }
}
