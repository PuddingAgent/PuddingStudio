using System.Security.Cryptography.X509Certificates;
using Google.Protobuf;
using Microsoft.Extensions.Logging;
using PuddingExecution.Contracts;
using PuddingNode.Broker;
using PuddingNode.CA;
using PuddingNode.Scheduler;
using Wire = PuddingNode.Protocol.V1;

namespace PuddingNode.Control;

public sealed record ForceUnbindResult(string? NodeId, NodeState? State, bool Released)
{
    public const string Action = "force_unbind";
}

/// <summary>Coordinates durable registration and live broker state. No network waits under the registry lock.</summary>
public sealed partial class NodeControl : IDisposable, IRemoteToolResolver, IRemoteCliResolver
{
    private readonly Lock _gate = new();
    private readonly NodeRegistry _registry;
    private readonly NodeBroker _broker;
    private readonly PuddingNodeCA _ca;
    private readonly TimeProvider _clock;
    private readonly ILogger<NodeControl> _log;
    private readonly Dictionary<NodeId, NodeConnection> _links = [];
    private bool _disposed;

    internal bool UseReadWritePatch { get; }
    internal NodeEndpoint Endpoint { get; }
    private readonly string _prefix;

    public NodeControl(string databasePath, TimeProvider clock, ILogger<NodeControl> log, NodeEndpoint endpoint,
        bool useReadWritePatch = false)
    {
        Endpoint = endpoint;
        // A bare digest was issued only by the original plain listener. Never upgrade it into a TLS credential.
        _prefix = endpoint.Mode switch
        {
            TransportMode.Plain => "",
            TransportMode.Tls => "tls:",
            TransportMode.Mtls => $"mtls:{NodeCertificates.Pin(endpoint.SigningRoot!)}:",
            _ => throw new ArgumentException(nameof(endpoint))
        };
        if (endpoint.Mode == TransportMode.Plain)
            log.LogWarning("节点监听使用明文 HTTP/2，配对码、令牌和操作内容未加密。仅允许可信来源 {Network}。", endpoint.TrustedNetwork);
        UseReadWritePatch = useReadWritePatch;
        _clock = clock;
        _log = log;
        _registry = new(databasePath);
        var nodes = _registry.Read();
        _ca = new(_registry.Revocations(nodes), clock, endpoint.Mode, endpoint.SigningRoot,
            nodes.Where(n => !n.Revoked && endpoint.Mode != TransportMode.Mtls &&
                n.Digest.Length == _prefix.Length + 64 && n.Digest.StartsWith(_prefix, StringComparison.Ordinal))
                .Select(n => new TokenIdentity(n.Id, n.Digest[_prefix.Length..], endpoint.Mode)));
        _broker = new(_ca, LookupPolicy, clock,
            generationFloor: nodes.Select(n => n.Generation).DefaultIfEmpty().Max());
        RestoreOperations();
    }

    internal DateTimeOffset Now => _clock.GetUtcNow();

    private NodePolicy? LookupPolicy(NodeId id) =>
        _registry.Read(id: id).SingleOrDefault() is { Revoked: false } node &&
        (Endpoint.Mode != TransportMode.Mtls || node.Digest == _prefix + id)
            ? NodeRegistration.Policy(node.Workspace) : null;

    public PairingCode Invite(string workspace) => _ca.Invite(NodeRegistration.Policy(workspace));

    internal Wire.CertificateReply Join(Wire.JoinRequest request)
    {
        lock (_gate)
        {
            var enrollment = _ca.Enroll(request.Token.Span, request.CsrDer.Span, request.HardwareFingerprint);
            using var cert = enrollment.Certificate;
            var workspace = enrollment.Policy.Workspaces.Single();
            if (cert != null)
            {
                _registry.Add(enrollment.Id, _prefix + enrollment.Id, workspace);
                return new() { CertificateDer = ByteString.CopyFrom(cert.RawData) };
            }
            var identity = _ca.AuthenticateToken(enrollment.NodeToken, Endpoint.Mode);
            _registry.Add(identity.Id, _prefix + identity.TokenDigest, workspace);
            return new() { NodeToken = ByteString.CopyFrom(enrollment.NodeToken) };
        }
    }

    internal bool ValidateClient(X509Certificate2 peer)
    {
        try { _ca.Authenticate(peer); return true; }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        { return false; }
    }

    internal Wire.CertificateReply Rotate(X509Certificate2 peer, Wire.RotateRequest request)
    {
        lock (_gate)
        {
            if (LookupPolicy(_ca.Authenticate(peer).Id) == null) throw new UnauthorizedAccessException();
            using var next = _ca.Rotate(peer, request.CsrDer.Span);
            return new() { CertificateDer = ByteString.CopyFrom(next.RawData) };
        }
    }

    internal NodeConnection Connect(string authorization, Wire.Hello hello, X509Certificate2? peer = null)
    {
        lock (_gate)
        {
            var link = Endpoint.Mode == TransportMode.Mtls
                ? _broker.Connect(peer ?? throw new UnauthorizedAccessException(), hello)
                : _broker.Connect(authorization, hello, Endpoint.Mode);
            try
            {
                var facts = hello.Facts.Where(f => NodeRegistration.IsDisplayFact(f.Key, f.Value))
                    .ToDictionary(f => f.Key, f => f.Value);
                _registry.Connected(link.Id, link.Generation, facts, _clock.GetUtcNow());
                Resume(link);
                var node = _registry.Read(id: link.Id).Single();
                _links[link.Id] = link;
                ObserveState(link.Id, node.Workspace, State(node));
                _connected.TrySetResult();
                _connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _log.LogInformation("Node {NodeId} online, generation {Generation}", link.Id, link.Generation);
                return link;
            }
            catch
            {
                _broker.Disconnect(link);
                throw;
            }
        }
    }

    internal void Disconnect(NodeConnection link)
    {
        lock (_gate)
        {
            _broker.Disconnect(link);
            if (_links.GetValueOrDefault(link.Id) != link) return;
            _links.Remove(link.Id);
            ObserveLink(link.Id);
            _log.LogInformation("Node {NodeId} offline, generation {Generation}", link.Id, link.Generation);
        }
    }

    private NodeState State(NodeRegistration node) => node.Revoked ? NodeState.Revoked :
        node.Draining ? NodeState.Draining : _broker.StateOf(node.Id);

    public IReadOnlyList<NodeView> List(string workspace)
    {
        lock (_gate)
            return _registry.Read(workspace).Select(n => View(n, detail: false)).ToList();
    }

    public NodeView? Detail(string workspace, NodeId id)
    {
        lock (_gate)
            return _registry.Read(workspace, id).SingleOrDefault() is { } node ? View(node, detail: true) : null;
    }

    private NodeView View(NodeRegistration n, bool detail)
    {
        var state = State(n);
        // Registrations from earlier connections may still contain arbitrary facts.
        var facts = n.Facts.Where(f => NodeRegistration.IsDisplayFact(f.Key, f.Value)).ToDictionary();
        if (_links.TryGetValue(n.Id, out var link) && !link.Closed.IsCancellationRequested)
            foreach (var key in link.ProbeKeys) facts[key] = "true";
        var history = _telemetry.GetValueOrDefault(n.Id)?.History;
        var last = history?.LastOrDefault();
        var metrics = last?.Generation == n.Generation ? last.Metrics : null;
        return new NodeView(n.Id.ToString(), n.Name, facts.GetValueOrDefault("os"), facts,
            state.ToString(), n.Heartbeat is long ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null,
            n.Generation, _links.GetValueOrDefault(n.Id)?.RttMs, n.Agent,
            state == NodeState.Online && n.Agent == null && !Busy(n.Id), n.Draining)
        {
            DaemonVersion = metrics?.DaemonVersion ?? facts.GetValueOrDefault("daemon.version"),
            Metrics = metrics,
            HeartbeatHistory = detail ? history?.ToArray() ?? [] : null
        };
    }

    public void AuditManagement(string actor, string workspace, string action, string? node, string? agent,
        string? task, int status)
    {
        lock (_gate) _registry.Audit(Now, actor, workspace, action, node, agent, task, status);
    }

    private NodeRegistration Require(string workspace, NodeId id) =>
        _registry.Read(workspace, id).SingleOrDefault() ?? throw new NodeUnavailableException("此工作区没有该节点。");

    public void Rename(string workspace, NodeId id, string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 100 || name.Any(char.IsControl))
            throw new ArgumentException("请填写 1 到 100 个字符的节点名称。");
        lock (_gate)
        {
            Require(workspace, id);
            _registry.Rename(id, name.Trim());
        }
    }

    public void Drain(string workspace, NodeId id, bool drain)
    {
        lock (_gate)
        {
            if (Require(workspace, id).Revoked) throw new NodeUnavailableException("节点已吊销。");
            _registry.Drain(id, drain);
            ObserveState(id, workspace, drain ? NodeState.Draining : _broker.StateOf(id));
        }
    }

    public void Revoke(string workspace, NodeId id)
    {
        lock (_gate)
        {
            Require(workspace, id);
            _registry.Revoke(id);
            _ca.Revocations.Revoke(id);
            ObserveState(id, workspace, NodeState.Revoked);
            foreach (var op in _operations.Values.Where(o => o.Node == id))
                op.Fail("节点已吊销。", _registry.Save);
        }
    }

    public string? Binding(string workspace, string agent)
    {
        lock (_gate) return _registry.Binding(workspace, agent);
    }

    public string? TaskOverride(string workspace, string task)
    {
        lock (_gate) return _registry.Binding(workspace, "", task);
    }

    private void CheckTarget(string workspace, string agent, NodeId id)
    {
        var node = Require(workspace, id);
        var state = State(node);
        if (state == NodeState.Revoked)
            throw new NodeUnavailableException("工作节点已吊销，请联系管理员重新绑定。") { ErrorCode = "node.revoked" };
        if (state == NodeState.Draining)
            throw new NodeUnavailableException("工作节点已暂停派单，请等待管理员恢复。") { ErrorCode = "node.busy" };
        if (state != NodeState.Online)
            throw new NodeUnavailableException("工作节点连接不可用，请等待节点重新上线。") { ErrorCode = "node.offline" };
        if (node.Agent != null && node.Agent != agent || Busy(id, exceptAgent: agent))
            throw new NodeUnavailableException("节点已被其他智能体占用，请等待释放。") { ErrorCode = "node.busy" };
        var result = NodeScheduler.Select(new(workspace, [], [], IsolationTier.SharedHost,
                EgressEnforcement.Advisory, ResourceBudget.Light),
            [new(id, state, !node.Revoked, NodeRegistration.Policy(workspace), _links.GetValueOrDefault(id)?.Capabilities.ToArray() ?? [],
                [], 1, ResourceBudget.Light, 0, 0, _links.GetValueOrDefault(id)?.RttMs ?? 0, 0, [])]);
        if (result.Selected == null) throw new NodeUnavailableException(result.Rejections[id]);
    }

    public void SetTaskOverride(string workspace, string task, string agent, NodeId? node)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(task);
        ArgumentException.ThrowIfNullOrWhiteSpace(agent);
        lock (_gate)
        {
            if (_operations.Values.Any(o => o.Workspace == workspace && o.TaskId == task && !o.Done))
                throw new NodeUnavailableException("请等待任务中的操作结束。");
            if (node != null) CheckTarget(workspace, agent, node);
            _registry.Override(workspace, task, node);
        }
    }

    public void BindNew(string workspace, string agent, NodeId node)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agent);
        lock (_gate)
        {
            if (_registry.Binding(workspace, agent) != null) throw new NodeUnavailableException("该智能体已有绑定。");
            CheckTarget(workspace, agent, node);
            _registry.Bind(workspace, agent, node);
        }
    }

    public void Release(string workspace, string agent)
    {
        lock (_gate) _registry.Bind(workspace, agent, null);
    }

    // A recovery action has no remote target. Never resolve a lease or send Git to a lost node.
    public ForceUnbindResult TryForceUnbind(string workspace, string agent, string actor, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            var current = _registry.Binding(workspace, agent);
            if (current == null) return new(null, null, false);
            var state = State(Require(workspace, new(Guid.Parse(current))));
            if (state is not (NodeState.Offline or NodeState.Fenced or NodeState.Revoked))
                return new(current, state, false);

            // Connect, dispatch and binding changes use this same gate. Keep pending receipts intact.
            _registry.ForceUnbind(Now, actor, workspace, agent, current);
            return new(current, state, true);
        }
    }

    public async Task RebindAsync(string workspace, string agent, NodeId? target,
        Func<CancellationToken, Task<bool>> localClean, CancellationToken ct)
    {
        RemoteNode? source;
        lock (_gate)
        {
            var current = _registry.Binding(workspace, agent);
            if (current == target?.ToString()) return;
            if (target != null) CheckTarget(workspace, agent, target);
            source = Resolve(workspace, agent);
            if (source != null && Busy(source.Lease.PrimaryNodeId))
                throw new NodeUnavailableException("请等待节点操作结束。");
        }

        bool clean = source == null ? await localClean(ct) : await source.GitCleanAsync(ct);
        if (!clean) throw new NodeUnavailableException("无法确认原工作区干净，请检查 Git 状态并提交或暂存改动。");
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            if (_registry.Binding(workspace, agent) != source?.Lease.PrimaryNodeId.ToString()
                || source != null && Busy(source.Lease.PrimaryNodeId))
                throw new NodeUnavailableException("工作节点状态已改变，请重试。");
            if (target != null) CheckTarget(workspace, agent, target);
            _registry.Bind(workspace, agent, target);
        }
    }

    ICliSessionPort? IRemoteCliResolver.ResolveCli(string workspace, string agent, string? task) =>
        Resolve(workspace, agent, task);

    IRemoteToolNode? IRemoteToolResolver.Resolve(string workspace, string agent, string? task,
        Action<ConfirmedOperation> onReceipt) => Resolve(workspace, agent, task, onReceipt);

    public RemoteNode? Resolve(string workspace, string agent, string? task = null,
        Action<ConfirmedOperation>? onReceipt = null)
    {
        lock (_gate)
        {
            string? selected = (task == null ? null : _registry.Binding(workspace, agent, task))
                ?? _registry.Binding(workspace, agent);
            if (selected == null) return null;
            var id = new NodeId(Guid.Parse(selected));
            CheckTarget(workspace, agent, id);
            var facts = Require(workspace, id).Facts;
            return new(this, workspace, agent, task, id, new(facts.GetValueOrDefault("os", "unknown"),
                facts.GetValueOrDefault("arch", "unknown"), facts.GetValueOrDefault("shell", "unknown"),
                [], [], ConcurrencyMode.SingleAgentExclusive), onReceipt);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _connected.TrySetCanceled();
            _stateTimer?.Dispose();
            foreach (var writer in _subscribers.Keys) writer.TryComplete();
            _subscribers.Clear();
            _links.Clear();
            // Only unblock this process's waiters. Leave durable operations pending for the next Core.
            foreach (var op in _operations.Values) op.Fail("控制面已停止。");
            _broker.Dispose();
            _registry.Dispose();
        }
    }
}
