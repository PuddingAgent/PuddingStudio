using PuddingExecution.Contracts;

namespace PuddingNode.Scheduler;

public sealed record CacheKey(string Repository, string Branch, string DependencyFingerprint);
public sealed record ResourceBudget(double Cores, int MemoryMiB, int DiskMiB)
{
    public static ResourceBudget Light { get; } = new(1, 1536, 256);
    public static ResourceBudget Standard { get; } = new(2, 4096, 1024);
    public static ResourceBudget Heavy { get; } = new(4, 8192, 2048);

    internal bool Fits(ResourceBudget free) =>
        double.IsFinite(free.Cores) && Cores > 0 && MemoryMiB > 0 && DiskMiB > 0
        && free.Cores >= Cores && free.MemoryMiB >= MemoryMiB && free.DiskMiB >= DiskMiB;
}

/// <summary>控制面的一次采样。压力与计费成本归一到 [0,1]，所有名额与租约均由控制面确认。</summary>
public sealed record NodeCandidate(NodeId Id, NodeState State, bool CertificateValid, NodePolicy Policy,
    IReadOnlyCollection<CapabilityTag> Facts, IReadOnlyCollection<StageLease> ActiveLeases,
    int FreeSlots, ResourceBudget Free, double CpuPressure, double MemoryPressure, int RttMs,
    double Cost, IReadOnlyCollection<CacheKey> WarmSlots);

public sealed record SchedulingRequest(string Workspace, IReadOnlyCollection<CapabilityTag> Requires,
    IReadOnlyCollection<string> Tolerations, IsolationTier MinIsolation, EgressEnforcement MinEgress,
    ResourceBudget Budget, string? TrustZone = null, CacheKey? Target = null,
    StageLease? Pin = null, NodeId? AvoidHost = null);

public sealed record NodeScore(NodeId Node, double Cache, double Load, double Network, double Scarcity)
{
    public double Total => Cache + Load + Network + Scarcity;
}

public sealed record ScheduleResult(NodeScore? Selected, IReadOnlyDictionary<NodeId, string> Rejections);

/// <summary>纯快照决策。无合格节点时返回拒绝原因，由上层排队，不自动迁移已固定的阶段。</summary>
public static class NodeScheduler
{
    public static ScheduleResult Select(SchedulingRequest request, IEnumerable<NodeCandidate> candidates)
    {
        var rejected = new Dictionary<NodeId, string>();
        var ranked = new List<NodeScore>();
        foreach (var node in candidates)
        {
            IReadOnlySet<CapabilityTag> facts;
            try { facts = node.Policy.EffectiveCapabilities(node.Facts); }
            catch (ArgumentException)
            {
                rejected.Add(node.Id, "节点能力声明无效");
                continue;
            }
            if (Reject(node, request, facts) is { } reason)
                rejected.Add(node.Id, reason);
            else
                ranked.Add(Score(node, request, facts));
        }
        return new(ranked.OrderByDescending(s => s.Total).ThenBy(s => s.Node.Value).FirstOrDefault(), rejected);
    }

    private static string? Reject(NodeCandidate n, SchedulingRequest r, IReadOnlySet<CapabilityTag> facts)
    {
        var policy = n.Policy;
        if (n.State != NodeState.Online || !n.CertificateValid) return "节点离线、暂停派单或证书无效";
        if (!policy.Workspaces.Contains(r.Workspace) || r.TrustZone != null && policy.TrustZone != r.TrustZone)
            return "工作区或信任区不匹配";
        if (!Enum.IsDefined(r.MinIsolation) || !Enum.IsDefined(r.MinEgress)
            || policy.Isolation < r.MinIsolation || policy.Egress < r.MinEgress)
            return "隔离或出站限制不足";
        if (!r.Requires.All(facts.Contains)) return "缺少指定能力或版本";
        foreach (var taint in policy.Taints)
        {
            if (taint.DegradedCapability is { } key)
            {
                if (r.Requires.Any(t => t.Key == key)) return $"能力暂不可用 {key}";
            }
            else if (!r.Tolerations.Contains(taint.Name, StringComparer.Ordinal))
                return $"节点受限 {taint.Name}";
        }

        if (n.CpuPressure is not (>= 0 and <= 1) || n.MemoryPressure is not (>= 0 and <= 1)
            || n.Cost is not (>= 0 and <= 1) || n.RttMs < 0 || n.FreeSlots < 0
            || n.FreeSlots > policy.Capacity - n.ActiveLeases.Count)
            return "节点资源数据无效";

        // 已分配阶段使用自己的槽位和预算，不再申请第二个名额。
        if (r.Pin is { } pin)
            return n.Id == pin.PrimaryNodeId && n.ActiveLeases.Contains(pin) ? null : "等待原节点与租约恢复";
        if (n.FreeSlots == 0 || n.ActiveLeases.Count >= policy.Capacity) return "等待可用槽位";
        return r.Budget.Fits(n.Free) ? null : "剩余资源不足";
    }

    private static NodeScore Score(NodeCandidate n, SchedulingRequest r, IReadOnlySet<CapabilityTag> facts)
    {
        double cache = r.Target != null && n.WarmSlots.Contains(r.Target) ? 35 : 0;
        double load = 10d * n.FreeSlots / n.Policy.Capacity + 10 * (1 - n.CpuPressure) + 10 * (1 - n.MemoryPressure);
        if ((n.Policy.ParentId ?? n.Id) == r.AvoidHost) load *= 0.5;
        double network = 10d / (1 + n.RttMs / 100d) + 10 * (1 - n.Cost);
        bool reserved = facts.Any(t => IsScarce(t) && !r.Requires.Contains(t));
        return new(n.Id, cache, load, network, reserved ? 0 : 15);
    }

    private static bool IsScarce(CapabilityTag tag) => tag is
        { Key: "cap.gpu", Value: not ("false" or "absent") }
        or { Key: "os", Value: "macos" }
        or { Key: "toolchain.msbuild_winui", Value: "true" };
}
