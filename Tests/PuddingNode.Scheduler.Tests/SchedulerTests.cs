using PuddingExecution.Contracts;

namespace PuddingNode.Scheduler.Tests;

[Trait("Component", "PuddingNode.Scheduler")]
public sealed class SchedulerTests
{
    private static readonly CapabilityTag Linux = new("os", "linux");
    private static readonly CapabilityTag Dotnet = new("toolchain.dotnet", "10.0");
    private static readonly CapabilityTag Gpu = new("cap.gpu", "nvidia");
    private static readonly CacheKey Target = new("repo", "branch", "deps");
    private static readonly SchedulingRequest Request = new("default", [Linux, Dotnet], [],
        IsolationTier.Container, EgressEnforcement.Strict, ResourceBudget.Standard, "lan", Target);

    private static NodePolicy Policy(params Taint[] taints) =>
        new("lan", ["default"], [Linux, Dotnet, Gpu], taints, IsolationTier.Vm, EgressEnforcement.Strict);

    private static NodeCandidate Candidate() => new(new(Guid.NewGuid()), NodeState.Online, true,
        Policy(), [Linux, Dotnet], [], 1, ResourceBudget.Standard, 0, 0, 0, 0, []);

    [Theory]
    [InlineData(NodeState.Offline)]
    [InlineData(NodeState.Suspect)]
    [InlineData(NodeState.Draining)]
    [InlineData(NodeState.Revoked)]
    [InlineData(NodeState.Fenced)]
    public void NeverSchedulesToDisconnectedOrDrainingNodes(NodeState state)
    {
        var node = Candidate() with { State = state, WarmSlots = [Target] };
        Assert.Null(NodeScheduler.Select(Request, [node]).Selected);
    }

    [Fact]
    public void MalformedFactsCannotBlockOtherNodes()
    {
        var good = Candidate();
        var bad = Candidate() with { Facts = [Linux, Linux] };
        var result = NodeScheduler.Select(Request, [bad, good]);
        Assert.Equal(good.Id, result.Selected!.Node);
        Assert.Contains(bad.Id, result.Rejections.Keys);
    }

    [Fact]
    public void HardFiltersWinEvenWithPerfectAffinity()
    {
        var n = Candidate() with { WarmSlots = [Target] };
        NodeCandidate[] excluded =
        [
            n with { CertificateValid = false },
            n with { Facts = [Linux, new("toolchain.dotnet", "9.0")] },
            n with { Policy = new("lan", ["other"], n.Facts, [], IsolationTier.Vm, EgressEnforcement.Strict) },
            n with { Policy = new("other", ["default"], n.Facts, [], IsolationTier.Vm, EgressEnforcement.Strict) },
            n with { Policy = new("lan", ["default"], n.Facts, [], IsolationTier.SharedHost, EgressEnforcement.Strict) },
            n with { Policy = new("lan", ["default"], n.Facts, [], IsolationTier.Vm, EgressEnforcement.Advisory) },
            n with { Policy = new("lan", ["default"], [Linux], [], IsolationTier.Vm, EgressEnforcement.Strict) },
            n with { CpuPressure = double.NaN },
            n with { Free = ResourceBudget.Standard with { Cores = 1 } },
            n with { Free = ResourceBudget.Standard with { MemoryMiB = 4095 } },
            n with { Free = ResourceBudget.Standard with { DiskMiB = 1023 } },
            n with { FreeSlots = 0 }
        ];
        foreach (var node in excluded)
        {
            var result = NodeScheduler.Select(Request, [node]);
            Assert.Null(result.Selected);
            Assert.Single(result.Rejections);
        }
    }

    [Fact]
    public void EveryTaintNeedsExplicitToleranceAndDegradationIsLocal()
    {
        var node = Candidate() with { Policy = Policy(new("dedicated"), new("maintenance")) };
        Assert.Null(NodeScheduler.Select(Request with { Tolerations = ["dedicated"] }, [node]).Selected);
        var accepted = Request with { Tolerations = ["dedicated", "maintenance"] };
        Assert.NotNull(NodeScheduler.Select(accepted, [node]).Selected);
        node = node with { Policy = Policy(new Taint("degraded", Dotnet.Key)) };
        Assert.Null(NodeScheduler.Select(Request, [node]).Selected);
        Assert.NotNull(NodeScheduler.Select(Request with { Requires = [Linux] }, [node]).Selected);
    }

    [Fact]
    public void PinRequiresSameNodeSlotAndLeaseEvenWhenAnotherNodeIsWarm()
    {
        var node = Candidate();
        StageLease lease = new(node.Id, "slot1", "lease");
        node = node with { ActiveLeases = [lease], FreeSlots = 0 };
        var warm = Candidate() with { WarmSlots = [Target] };
        var pinned = Request with { Pin = lease };
        Assert.Null(NodeScheduler.Select(Request, [node]).Selected);
        Assert.Equal(node.Id, NodeScheduler.Select(pinned, [warm, node]).Selected!.Node);
        Assert.Null(NodeScheduler.Select(pinned, [warm, node with { State = NodeState.Suspect }]).Selected);
        Assert.Null(NodeScheduler.Select(pinned with { Pin = lease with { LeaseId = "old" } }, [node]).Selected);
        Assert.Null(NodeScheduler.Select(pinned with { Pin = lease with { WorktreeSlotId = "slot2" } }, [node]).Selected);
    }

    [Fact]
    public void WorktreeCapacityAndNormalizedPressureAffectLoad()
    {
        var n = Candidate();
        var partial = n with
        {
            Policy = new("lan", ["default"], n.Facts, [], IsolationTier.Vm, EgressEnforcement.Strict,
                ConcurrencyMode.MultiAgentWorktree, 2),
            ActiveLeases = [new(n.Id, "slot1", "lease")],
            CpuPressure = 0.5, MemoryPressure = 0.5, RttMs = 100, Cost = 0.5
        };
        var score = NodeScheduler.Select(Request, [partial]).Selected!;
        Assert.Equal(15, score.Load);
        Assert.Equal(10, score.Network);
        var idle = Candidate();
        Assert.Equal(idle.Id, NodeScheduler.Select(Request, [partial, idle]).Selected!.Node);
    }

    [Fact]
    public void ExactWarmFingerprintScores35AndAvoidHostReducesPreference()
    {
        var warm = Candidate() with { WarmSlots = [Target] };
        var stale = Candidate() with { WarmSlots = [Target with { DependencyFingerprint = "old" }] };
        var score = NodeScheduler.Select(Request, [stale, warm]).Selected!;
        Assert.Equal(warm.Id, score.Node);
        Assert.Equal(100, score.Total);
        Assert.Equal(65, NodeScheduler.Select(Request, [stale]).Selected!.Total);
        var other = Candidate() with { WarmSlots = [Target] };
        Assert.Equal(other.Id, NodeScheduler.Select(Request with { AvoidHost = warm.Id }, [warm, other]).Selected!.Node);
    }

    [Fact]
    public void ScarceDevicesYieldToOrdinaryHostsAndTiesAreStable()
    {
        var a = Candidate();
        var b = Candidate();
        var gpu = Candidate() with { Facts = [Linux, Dotnet, Gpu] };
        Assert.Equal(0, NodeScheduler.Select(Request, [gpu]).Selected!.Scarcity);
        Assert.Equal(a.Id, NodeScheduler.Select(Request, [gpu, a]).Selected!.Node);
        var score = NodeScheduler.Select(Request with { Requires = [Gpu] }, [a, gpu]).Selected!;
        Assert.Equal(gpu.Id, score.Node);
        Assert.Equal(15, score.Scarcity);
        Assert.Equal(NodeScheduler.Select(Request, [a, b]).Selected, NodeScheduler.Select(Request, [b, a]).Selected);
    }
}
