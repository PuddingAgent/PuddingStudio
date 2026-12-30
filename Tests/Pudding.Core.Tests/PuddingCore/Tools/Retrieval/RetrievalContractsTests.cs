using PuddingCode.Tools.Retrieval;

namespace PuddingCoreTests.Tools.Retrieval;

/// <summary>RetrievalCoverage 的 IsComplete 硬性语义单测。</summary>
[TestClass]
[TestCategory("Component.PuddingCore")]
public sealed class RetrievalCoverageTests
{
    [TestMethod]
    public void Complete_IsComplete_True()
    {
        Assert.IsTrue(RetrievalCoverage.Complete().IsComplete);
        Assert.IsTrue(RetrievalCoverage.Complete(["scanned 12 files"]).IsComplete);
    }

    [TestMethod]
    public void NonComplete_Status_IsComplete_False()
    {
        Assert.IsFalse(RetrievalCoverage.Partial("stopped at directory 3/10").IsComplete);
        Assert.IsFalse(RetrievalCoverage.Of(RetrievalCoverageStatus.Truncated, "hit limit 20").IsComplete);
        Assert.IsFalse(RetrievalCoverage.Of(RetrievalCoverageStatus.Timeout, "regex budget exhausted").IsComplete);
        Assert.IsFalse(RetrievalCoverage.Of(RetrievalCoverageStatus.Unavailable, "index backend offline").IsComplete);
        Assert.IsFalse(RetrievalCoverage.Of(RetrievalCoverageStatus.ContractError, "invalid glob").IsComplete);
    }

    [TestMethod]
    public void IsComplete_Is_Derived_From_Status_Ignoring_Ctor_Arg()
    {
        // 硬性语义：IsComplete 由 Status 唯一推导 —— 调用方误传也不能构造出矛盾状态。
        var forcedFalse = new RetrievalCoverage(RetrievalCoverageStatus.Complete, [], isComplete: false);
        var forcedTrue = new RetrievalCoverage(RetrievalCoverageStatus.Partial, ["x"], isComplete: true);

        Assert.IsTrue(forcedFalse.IsComplete);
        Assert.IsFalse(forcedTrue.IsComplete);
    }
}

/// <summary>RetrievalQuery 默认值合同单测。</summary>
[TestClass]
[TestCategory("Component.PuddingCore")]
public sealed class RetrievalQueryContractTests
{
    [TestMethod]
    public void RetrievalQuery_Has_Specified_Defaults()
    {
        var query = new RetrievalQuery("统一检索", @"E:\github\AgentNetworkPlan\PuddingAgent\Source");

        Assert.AreEqual("统一检索", query.Query);
        Assert.AreEqual(@"E:\github\AgentNetworkPlan\PuddingAgent\Source", query.Scope);
        Assert.AreEqual(RetrievalMatchMode.Literal, query.Match);
        Assert.AreEqual(RetrievalCaseMode.Insensitive, query.Case);
        Assert.IsNull(query.Glob);
        Assert.AreEqual(RetrievalFreshness.Indexed, query.Freshness);
        Assert.AreEqual(20, query.Limit);
        Assert.IsNull(query.Cursor);
    }
}
