namespace PuddingExecution.Contracts.Tests;

[Trait("Component", "PuddingExecution.Contracts")]
public sealed class ContractTests
{
    [Fact]
    public void SevenPortsAndSeparateRuntimeView()
    {
        var ports = typeof(IExecutionEnvironment).GetProperties().Where(p => p.PropertyType.IsInterface);
        Assert.Equal(7, ports.Count());
        Assert.DoesNotContain(typeof(ExecutionRuntimeContext).GetProperties(), p => p.PropertyType == typeof(NodeId));
        // 覆盖率插桩会引用 netstandard 外观程序集。以实际运行时共享框架校验 BCL 边界。
        var framework = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        Assert.All(typeof(NodeId).Assembly.GetReferencedAssemblies(),
            reference => Assert.True(File.Exists(Path.Combine(framework, reference.Name + ".dll")), reference.Name));
    }

    [Fact]
    public void OperationsAndNodesHaveStableNonemptyIdentities()
    {
        var id = OperationId.New();
        Assert.Equal(id, new OperationId(id.Value));
        Assert.NotEqual(id, OperationId.New());
        Assert.Throws<ArgumentException>(() => new OperationId(" "));
        Assert.Throws<ArgumentException>(() => new OperationId("x\ny"));
        Assert.Throws<ArgumentException>(() => new NodeId(Guid.Empty));
    }

    [Fact]
    public void PolicySnapshotsInputsAndIntersectsExactFacts()
    {
        var tags = new List<CapabilityTag> { new("os", "linux"), new("cap.gpu", "true") };
        var policy = new NodePolicy("home", ["ws"], tags, [], IsolationTier.SharedHost, EgressEnforcement.Advisory);
        tags.Clear();
        var effective = policy.EffectiveCapabilities([new("os", "linux"), new("cap.gpu", "false"), new("trust_zone", "corp")]);
        Assert.Equal(new CapabilityTag("os", "linux"), Assert.Single(effective));
        Assert.Equal("home", policy.TrustZone);
        Assert.Throws<ArgumentException>(() => policy.EffectiveCapabilities([new("os", "linux"), new("os", "windows")]));
        Assert.Throws<ArgumentException>(() => policy.EffectiveCapabilities(
            Enumerable.Range(1, 65).Select(i => new CapabilityTag($"key{i}", "true"))));
    }

    [Fact]
    public void ExclusiveModeRejectsExtraSlots()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new NodePolicy("lan", ["ws"], [], [], IsolationTier.Vm, EgressEnforcement.Strict, capacity: 2));
    }
}
