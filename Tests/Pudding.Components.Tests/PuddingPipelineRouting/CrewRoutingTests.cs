using System.Text.Json;
using PuddingPipelineDsl;
using PuddingPipelineRouting;

namespace PuddingPipelineRoutingTests;

[TestClass, TestCategory("Component.PuddingPipelineRouting"), TestCategory("Domain.Governance")]
public sealed class CrewRoutingTests
{
    [TestMethod]
    [DataRow("coder", "codex")]
    [DataRow("coder", "antigravity")]
    [DataRow("coder", "dsh")]
    [DataRow("verifier", "builtin")]
    public void RoutesOnlyLiveIdleCrewByRole(string role, string driver)
    {
        var node = JsonSerializer.Deserialize<PipelineNodeSpec>($$$"""
            {"nodeId":"n","title":"task","executorPool":{"scope":"taskCrew","roleTag":"{{{role}}}"}}
            """, PipelineDslJson.Options)!;
        var pool = node.ExecutorPool!;
        var live = new CrewCandidate("live", role, driver, true);
        CrewCandidate[] candidates = [live with { Id = "frozen", Available = false },
            live with { Id = "busy" }, live with { Id = "author" }, live with { Id = "wrong", Role = "other" },
            live with { Id = "unknown", Driver = "unknown" }, live];
        Assert.AreEqual("live", CrewRouting.Select(pool, candidates, ["busy", "author"])?.Id);
        Assert.IsNull(CrewRouting.Select(pool, candidates[..^1], ["busy", "author"]));
        Assert.IsNull(CrewRouting.Select(pool with { Scope = "global" }, candidates, []));
        Assert.IsNull(CrewRouting.Select(pool with { RoleTag = "other" }, candidates, []));
    }

    [TestMethod]
    public void BoundaryOnlyDslAndFramework()
    {
        var references = typeof(CrewRouting).Assembly.GetReferencedAssemblies()
            .Select(a => a.Name!).Where(n => n.StartsWith("Pudding", StringComparison.Ordinal)).ToArray();
        CollectionAssert.AreEqual(new[] { "PuddingPipelineDsl" }, references);
        Assert.IsFalse(AppDomain.CurrentDomain.GetAssemblies().Any(a =>
            a.GetName().Name is "PuddingHost" or "PuddingPlatform" or "PuddingRuntime" or "Microsoft.Build"));
    }
}
