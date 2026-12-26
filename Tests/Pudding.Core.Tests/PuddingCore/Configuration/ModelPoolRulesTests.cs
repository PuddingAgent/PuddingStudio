using System.Text.Json;
using PuddingCode.Configuration;

namespace PuddingCoreTests.Configuration;

[TestClass]
[TestCategory("Component.PuddingCore")]
public sealed class ModelPoolRulesTests
{
    private static readonly ModelPoolMember Member = new()
    {
        MemberId = "m1", SourceKind = "cli", ProviderId = "local", ModelId = "test", MaxConcurrent = 8
    };
    private static readonly ModelPool Pool = new() { PoolId = "p", Name = "测试", Members = [Member] };
    private static readonly UnifiedModel Model = new("cli", "local", "test", "本机", "模型", true, [], 3, 6, [],
        new() { ReasoningEffort = "medium", Temperature = 1, Extra = new() { ["a"] = JsonSerializer.SerializeToElement(2) } });

    [TestMethod]
    public void InvalidReferencesAndLimitsAreRejected()
    {
        foreach (var member in new[]
        {
            Member with { MemberId = "" }, Member with { SourceKind = "unknown" },
            Member with { ModelId = "missing" }, Member with { ProviderId = "missing" },
            Member with { SourceKind = "api" }, Member with { Priority = -1 },
            Member with { MaxConcurrent = 0 }, Member with { Weight = 0 },
            Member with { Parameters = new() { Temperature = -1 } },
            Member with { Parameters = new() { MaxOutputTokens = 0 } }, null!
        })
            Assert.Throws<ModelConfigException>(() => ModelPoolRules.Validate(Pool with { Members = [member] }, [Model]));
        foreach (var pool in new[]
        {
            Pool with { MaxConcurrent = -1 }, Pool with { Members = [Member, Member] },
            Pool with { AgentAcquisitionMode = "unknown" }, Pool with { RoutingStrategy = "unknown" },
            Pool with { ExcludedModelPatterns = [" "] }, Pool with { PoolId = "../test" }
        })
            Assert.Throws<ModelConfigException>(() => ModelPoolRules.Validate(pool));
    }

    [TestMethod]
    public void ExpansionHonorsCanonicalReferenceFiltersPriorityAndParameters()
    {
        var pool = Pool with
        {
            ExcludedModelPatterns = ["*FLASH*"],
            Members = [
                Member with { Priority = 5 },
                Member with { MemberId = "m2", MaxConcurrent = 2, Parameters = new() {
                    ReasoningEffort = "high", Extra = new() { ["b"] = JsonSerializer.SerializeToElement(3) } } },
                Member with { MemberId = "m3", Enabled = false },
                Member with { MemberId = "m4", ModelId = "test-flash" },
                Member with { MemberId = "m5", ModelId = "missing" },
                Member with { MemberId = "m6", SourceKind = "api" }
            ]
        };
        var candidates = ModelPoolRules.Expand(pool, [Model, Model with { ModelId = "test-flash" },
            Model with { SourceKind = "api", IsAvailable = false }]).Candidates;
        Assert.HasCount(2, candidates);
        Assert.AreEqual("m2", candidates[0].Member.MemberId);
        Assert.AreEqual(2, candidates[0].MaxConcurrent);
        Assert.AreEqual(3, candidates[1].MaxConcurrent);
        Assert.AreEqual("high", candidates[0].Parameters.ReasoningEffort);
        Assert.AreEqual(1d, candidates[0].Parameters.Temperature);
        Assert.HasCount(2, candidates[0].Parameters.Extra!);
        Assert.HasCount(1, candidates[1].Parameters.Extra!);
        Assert.IsEmpty(ModelPoolRules.Expand(pool with { IsEnabled = false }, [Model]).Candidates);
    }

    [TestMethod]
    public void DefaultPoolsAreIndependentAndOnlyCodingAllowsWrite()
    {
        var defaults = ModelPoolRules.Defaults().Pools;
        Assert.HasCount(4, defaults);
        Assert.IsTrue(defaults.All(p => p.IsSystem && p.Scope == "global" && p.IsEnabled));
        Assert.AreEqual("pool_coding", defaults.Single(p => p.AllowCodeWrite).PoolId);
        var replacement = defaults[0] with { Scope = "workspace", IsEnabled = false };
        var result = ModelPoolRules.Merge(defaults, [replacement, Pool]);
        Assert.HasCount(5, result);
        Assert.IsFalse(result.Single(x => x.PoolId == replacement.PoolId).IsEnabled);
        Assert.IsTrue(defaults[0].IsEnabled);
    }
}
