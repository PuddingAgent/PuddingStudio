using PuddingContextPolicy;

namespace PuddingContextPolicyTests;

[TestClass]
[TestCategory("Component.PuddingContextPolicy")]
[TestCategory("Domain.Governance")]
public sealed class PrefixCompactionPolicyTests
{
    [DataTestMethod]
    [DataRow(74, false, false, false)]
    [DataRow(75, true, false, false)]
    [DataRow(80, true, true, false)]
    [DataRow(85, true, true, true)]
    [DataRow(101, true, true, true)]
    public void TokenAndBytePressureIndependentlyDriveStages(int used, bool prepare, bool commit, bool wait)
    {
        var d = PrefixCompactionPolicy.Decide(used, 100, 1, 100);
            Assert.AreEqual(prepare, d.Prepare);
            Assert.AreEqual(commit, d.CommitReady);
            Assert.AreEqual(wait, d.WaitForCandidate);
        var transport = PrefixCompactionPolicy.Decide(1, 100, used, 100);
        Assert.AreEqual(prepare, transport.Prepare);
        Assert.AreEqual(commit, transport.CommitReady);
        Assert.AreEqual(used >= 95, transport.WaitForCandidate);
    }

    [TestMethod]
    public void HighMemoryPressureOnlyAdvancesPreparationForLargeHistories()
    {
        var normal = new PrefixCompactionThresholds();
        Assert.AreSame(normal, PrefixCompactionPolicy.ForMemoryPressure(normal, 800000, 90, 100));
        Assert.AreSame(normal, PrefixCompactionPolicy.ForMemoryPressure(normal, 800000, 0, 0));
        Assert.AreSame(normal, PrefixCompactionPolicy.ForMemoryPressure(normal, 12, 100, 100));
        var early = PrefixCompactionPolicy.ForMemoryPressure(normal, 800000, 100, 100);
        Assert.AreEqual(normal, early with { Prepare = normal.Prepare });
        Assert.IsFalse(PrefixCompactionPolicy.Decide(60, 100, 0, 0, thresholds: normal).Prepare);
        var decision = PrefixCompactionPolicy.Decide(60, 100, 0, 0, thresholds: early);
        Assert.IsTrue(decision.Prepare);
        Assert.IsFalse(decision.CommitReady);
        Assert.IsFalse(decision.WaitForCandidate);
        Assert.IsFalse(PrefixCompactionPolicy.Decide(60, 100, 0, 0, roundsSinceMaintenance: 1, thresholds: early).Prepare);
    }

    [TestMethod]
    public void CacheEpochCooldownNeverSuppressesCapacityProtection()
    {
        Assert.IsFalse(PrefixCompactionPolicy.Decide(81, 100, 1, 100, roundsSinceMaintenance: 1).Prepare);
        Assert.IsTrue(PrefixCompactionPolicy.Decide(90, 100, 1, 100, roundsSinceMaintenance: 1).WaitForCandidate);
        Assert.IsTrue(PrefixCompactionPolicy.Decide(70, 100, 1, 100, growthTokens: 30, roundsSinceMaintenance: 1).WaitForCandidate);
    }

    [TestMethod]
    public void RegisteredWindowScalesThresholdsAndSmallerInputLimitStillProtects()
    {
        Assert.IsFalse(PrefixCompactionPolicy.Decide(750_000, 2_000_000, 0, 0).Prepare);
        Assert.IsTrue(PrefixCompactionPolicy.Decide(750_000, 1_000_000, 0, 0).Prepare);
        Assert.IsTrue(PrefixCompactionPolicy.Decide(850_000, 1_000_000, 0, 0).WaitForCandidate);
        Assert.IsTrue(PrefixCompactionPolicy.Decide(100_000, 1_000_000, 0, 0, effectiveInputLimit: 100_000).WaitForCandidate);
        Assert.IsFalse(PrefixCompactionPolicy.Decide(700_000, 1_000_000, 0, 0,
            thresholds: new(.80, .85, .90, .40)).Prepare);
    }

    private static readonly FrozenCandidateDescriptor Frozen = new("fp", 2, "old", "route", "tools", "policy", ["a"], ["b"], 1);
    private static CurrentContextDescriptor Current(params string[] ids) => new(2, "new", "route", "tools", "policy", ids);

    [TestMethod]
    public void ToolFreeSummaryReuse_RequiresSameSourceAndIntactPrefixEvenWhenToolsChange()
    {
        string[] before = ["system", "a", "b"];
        var next = Current("system", "a", "b", "new") with { ToolSpecVersion = "changed" };
        Assert.IsFalse(PrefixCompactionPolicy.ValidateAppendOnly(Frozen, before, next).IsApplicable);
        Assert.IsTrue(PrefixCompactionPolicy.ValidateSummaryReuse(Frozen, before, next, "span", "span").IsApplicable);
        Assert.IsFalse(PrefixCompactionPolicy.ValidateSummaryReuse(Frozen, before, next, "span", "other").IsApplicable);
        Assert.IsFalse(PrefixCompactionPolicy.ValidateSummaryReuse(Frozen, before, next, "", "").IsApplicable);
        foreach (var invalid in new[] { next with { Generation = 3 }, next with { RouteVersion = "other" },
            next with { PolicyVersion = "other" }, next with { MessageIdentities = ["system", "a", "edited"] },
            next with { MessageIdentities = ["system", "a"] }, next with { MessageIdentities = ["changed", "a", "b"] } })
            Assert.IsFalse(PrefixCompactionPolicy.ValidateSummaryReuse(Frozen, before, invalid, "span", "span").IsApplicable);
    }

    [TestMethod]
    public void AppendedUserAndToolMessagesArePreservedButAnyFrozenMutationIsRejected()
    {
        string[] before = ["system", "a", "b"];
        Assert.IsTrue(PrefixCompactionPolicy.ValidateAppendOnly(Frozen, before, Current("system", "a", "b", "new-user", "tool")).IsApplicable);
        foreach (var after in new[] { new[] { "changed-system", "a", "b" }, new[] { "system", "a" }, new[] { "system", "x", "a", "b" }, new[] { "system", "b", "a" } })
            Assert.IsFalse(PrefixCompactionPolicy.ValidateAppendOnly(Frozen, before, Current(after)).IsApplicable);
        Assert.IsFalse(PrefixCompactionPolicy.ValidateAppendOnly(Frozen, before, Current(before) with { Generation = 3 }).IsApplicable);
        Assert.IsFalse(PrefixCompactionPolicy.ValidateAppendOnly(Frozen, before, Current(before) with { ToolSpecVersion = "changed" }).IsApplicable);
        Assert.IsFalse(PrefixCompactionPolicy.ValidateAppendOnly(Frozen, before, Current(before) with { RouteVersion = "changed" }).IsApplicable);
        Assert.IsFalse(PrefixCompactionPolicy.ValidateAppendOnly(Frozen, before, Current(before) with { PolicyVersion = "changed" }).IsApplicable);
    }
}
