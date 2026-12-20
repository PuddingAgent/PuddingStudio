using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PuddingPipelineDsl;

namespace PuddingPipelineDslTests;

[TestClass]
[TestCategory("Component.PuddingPipelineDsl")]
[TestCategory("Domain.Governance")]
public sealed class PipelineWorkflowCallTests
{
    [TestMethod]
    public void FixedAndDynamicCallsKeepOrderAndDoNotUseItemAsTemplate()
    {
        var fixedPlan = PipelineWorkflowCall.Parse("parent", new Dictionary<string, string> { ["graphIds"] = """["backend","web"]""" });
        CollectionAssert.AreEqual(new[] { "backend", "web" }, fixedPlan.Expand(new()).Select(c => c.GraphId).ToArray());
        var plan = PipelineWorkflowCall.Parse("parent", new Dictionary<string, string>
            { ["graphId"] = "implement", ["itemsFrom"] = "outputs.split.structuredOutput.items" });
        var calls = plan.Expand(new() { Outputs = new Dictionary<string, JsonElement>
            { ["split"] = JsonSerializer.SerializeToElement(new { structuredOutput = new { items = new object[] { "A", new { graphId = "other" } } } }) } });
        Assert.HasCount(2, calls);
        Assert.AreEqual("A", calls[0].Item!.Value.GetString());
        Assert.AreEqual("implement", calls[1].GraphId);
        CollectionAssert.AreEqual(new[] { "completed", "failed" },
            PipelinePortCatalog.GetOutputPorts("workflow").Select(p => p.Id).ToArray());
    }

    [TestMethod]
    [DataRow("graphId", "parent")]
    [DataRow("graphIds", "[]")]
    [DataRow("graphIds", "[\"a\",\"a\"]")]
    [DataRow("graphIds", "bad")]
    [DataRow("itemsFrom", "outputs.split")]
    public void ValidatorRejectsInvalidWorkflowCall(string key, string value)
    {
        var graph = new PipelineGraphDocument { GraphId = "parent", Title = "parent", Nodes =
            [new() { NodeId = "sub", Title = "child", Kind = "workflow", Config = new Dictionary<string, string> { [key] = value } }] };
        Assert.IsFalse(PipelineDocumentValidator.Validate(graph).IsValid);
    }

    [TestMethod]
    public void EmptyMalformedOrExcessiveBatchesFailClosed()
    {
        var plan = PipelineWorkflowCall.Parse("parent", new Dictionary<string, string>
            { ["graphId"] = "child", ["itemsFrom"] = "input.items" });
        foreach (var items in new object[] { Array.Empty<string>(), "text", new object[] { "ok", new { } }, new[] { 4 },
                     Enumerable.Repeat("item", PipelineWorkflowCall.MaxItems + 1).ToArray() })
            Assert.ThrowsExactly<InvalidOperationException>(() => plan.Expand(new() { Input = JsonSerializer.SerializeToElement(new { items }) }));
    }
}
