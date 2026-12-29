using System.Collections.Frozen;

namespace PuddingExecution.Contracts;

public sealed record NodeId
{
    public Guid Value { get; }
    public NodeId(Guid value) => Value = value != Guid.Empty ? value : throw new ArgumentException(nameof(value));
    public override string ToString() => Value.ToString("D");
}

/// <summary>全局唯一。重试沿用原编号与原始请求字节，禁止借重连更换载荷或重跑副作用。</summary>
public sealed record OperationId
{
    public string Value { get; }
    public OperationId(string value)
    {
        if (!IsValid(value)) throw new ArgumentException(nameof(value));
        Value = value;
    }

    public static bool IsValid(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 128 && !value.Any(char.IsControl);

    public static OperationId New() => new(Guid.NewGuid().ToString("N"));
    public override string ToString() => Value;
}

public sealed record CapabilityTag
{
    public string Key { get; }
    public string Value { get; }

    public CapabilityTag(string key, string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (key.Length > 128 || key.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_'))
            || value.Length > 256 || value.Contains('=') || value.Any(char.IsControl))
            throw new ArgumentException("无效能力标签");
        Key = key;
        Value = value;
    }

    public override string ToString() => $"{Key}={Value}";
}

/// <summary>默认 NoSchedule。降级污点仅影响依赖该能力的任务。</summary>
public sealed record Taint(string Name, string? DegradedCapability = null);
public enum NodeState { Offline, Online, Suspect, Draining, Fenced, Revoked }
public enum IsolationTier { SharedHost = 1, Container, Vm }
public enum EgressEnforcement { Advisory = 1, Strict }
public enum ConcurrencyMode { SingleAgentExclusive, MultiAgentWorktree }

/// <summary>由控制面在配对前核定。节点事实只能缩小能力范围，不能改写治理字段。</summary>
public sealed class NodePolicy
{
    public string TrustZone { get; }
    public FrozenSet<string> Workspaces { get; }
    public FrozenSet<CapabilityTag> AllowedCapabilities { get; }
    public FrozenSet<Taint> Taints { get; }
    public IsolationTier Isolation { get; }
    public EgressEnforcement Egress { get; }
    public ConcurrencyMode Mode { get; }
    public int Capacity { get; }
    public NodeId? ParentId { get; }

    public NodePolicy(string trustZone, IEnumerable<string> workspaces, IEnumerable<CapabilityTag> allowedCapabilities,
        IEnumerable<Taint> taints, IsolationTier isolation, EgressEnforcement egress,
        ConcurrencyMode mode = ConcurrencyMode.SingleAgentExclusive, int capacity = 1, NodeId? parentId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(trustZone);
        if (!Enum.IsDefined(isolation) || !Enum.IsDefined(egress) || !Enum.IsDefined(mode))
            throw new ArgumentException("未知治理选项");
        if (capacity < 1 || (mode == ConcurrencyMode.SingleAgentExclusive && capacity != 1))
            throw new ArgumentOutOfRangeException(nameof(capacity));
        TrustZone = trustZone;
        Workspaces = workspaces.ToFrozenSet(StringComparer.Ordinal);
        if (Workspaces.Any(string.IsNullOrWhiteSpace)) throw new ArgumentException(nameof(workspaces));
        AllowedCapabilities = allowedCapabilities.ToFrozenSet();
        Taints = taints.ToFrozenSet();
        Isolation = isolation;
        Egress = egress;
        Mode = mode;
        Capacity = capacity;
        ParentId = parentId;
    }

    public FrozenSet<CapabilityTag> EffectiveCapabilities(IEnumerable<CapabilityTag> probed)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<CapabilityTag>();
        foreach (var tag in probed)
        {
            if (!keys.Add(tag.Key) || keys.Count > 64)
                throw new ArgumentException("节点标签重复或超过 64 条");
            if (AllowedCapabilities.Contains(tag))
                result.Add(tag);
        }
        return result.ToFrozenSet();
    }
}

public sealed record StageLease(NodeId PrimaryNodeId, string WorktreeSlotId, string LeaseId);

/// <summary>只提供运行所需的能力视图。物理身份、地址、槽位由控制面单独保存。</summary>
public sealed record ExecutionRuntimeContext(string Os, string Arch, string Shell,
    IReadOnlyList<string> Toolchains, IReadOnlyList<string> SideCapabilities, ConcurrencyMode ConcurrencyMode);
