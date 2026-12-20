using Microsoft.VisualStudio.TestTools.UnitTesting;
using PuddingPipelineDsl;

namespace PuddingPipelineDslTests;

[TestClass]
[TestCategory("Component.PuddingPipelineDsl")]
[TestCategory("Domain.Governance")]
public sealed class PipelinePortCatalogTests
{
    private static string[] Ids(string kind, Dictionary<string, string>? cfg = null) =>
        PipelinePortCatalog.GetOutputPorts(kind, cfg).Select(p => p.Id).ToArray();

    [TestMethod]
    public void LinearComponents_ExposeOnlyOneOutput()
    {
        foreach (var kind in new[] { PipelineNodeKinds.Delay, PipelineNodeKinds.Transform, PipelineNodeKinds.EventEmit })
            CollectionAssert.AreEqual(new[] { "completed" }, Ids(kind));
    }

    [TestMethod]
    public void ErrorPort_IsOptIn()
    {
        var cfg = new Dictionary<string, string> { [PipelinePortCatalog.EnableErrorPortKey] = "true" };
        CollectionAssert.AreEqual(new[] { "completed", "failed" }, Ids(PipelineNodeKinds.Delay, cfg));
    }

    [TestMethod]
    public void Judge_HasTrueFalseUncertain()
    {
        CollectionAssert.AreEqual(new[] { "true", "false", "uncertain" }, Ids(PipelineNodeKinds.Judge));
    }

    [TestMethod]
    public void Classifier_PortsFollowChoicesAndAlwaysHaveFallback()
    {
        var cfg = new Dictionary<string, string> { [PipelinePortCatalog.ChoicesJsonKey] = "{\"bug\":\"b\",\"feature\":\"f\"}" };
        CollectionAssert.AreEqual(new[] { "choice:bug", "choice:feature", "fallback" }, Ids(PipelineNodeKinds.Classifier, cfg));
        CollectionAssert.AreEqual(new[] { "fallback" }, Ids(PipelineNodeKinds.Classifier));
    }

    [TestMethod]
    public void Scorer_SplitsOnlyWhenThresholdConfigured()
    {
        CollectionAssert.AreEqual(new[] { "completed" }, Ids(PipelineNodeKinds.Scorer));
        var cfg = new Dictionary<string, string> { [PipelinePortCatalog.ThresholdKey] = "4" };
        CollectionAssert.AreEqual(new[] { "pass", "belowThreshold" }, Ids(PipelineNodeKinds.Scorer, cfg));
    }

    [TestMethod]
    public void Counter_And_Gate_PortsMatchSemantics()
    {
        CollectionAssert.AreEqual(new[] { "withinLimit", "exceeded" }, Ids(PipelineNodeKinds.Counter));
        CollectionAssert.AreEqual(new[] { "completed", "rejected" }, Ids(PipelineNodeKinds.HumanGate));
    }

    [TestMethod]
    public void IsValidOutputPort_RejectsPortsTheComponentDoesNotHave()
    {
        Assert.IsTrue(PipelinePortCatalog.IsValidOutputPort(PipelineNodeKinds.Delay, null));
        Assert.IsFalse(PipelinePortCatalog.IsValidOutputPort(PipelineNodeKinds.Delay, "rejected"));
        Assert.IsTrue(PipelinePortCatalog.IsValidOutputPort(PipelineNodeKinds.Checker, "rejected"));
    }

    [TestMethod]
    public void ThresholdAliasUsesCanonicalValueWhenBothArePresent()
    {
        var cfg = new Dictionary<string, string> { ["passThreshold"] = "2.5" };
        CollectionAssert.AreEqual(new[] { "pass", "belowThreshold" }, Ids("scorer", cfg));
        Assert.IsTrue(PipelinePortCatalog.TryGetScorerThreshold(cfg, out var alias));
        Assert.AreEqual(2.5, alias);
        cfg["threshold"] = "-1.25";
        Assert.IsTrue(PipelinePortCatalog.TryGetScorerThreshold(cfg, out var canonical));
        Assert.AreEqual(-1.25, canonical);
        cfg["threshold"] = "NaN";
        Assert.IsFalse(PipelinePortCatalog.TryGetScorerThreshold(cfg, out _));
    }

    [TestMethod]
    public void BinaryJudgeUsesTheUpperThresholdAndCanExposeAnErrorPort()
    {
        var cfg = new Dictionary<string, string>();
        Assert.IsTrue(PipelinePortCatalog.TryGetJudgeThresholds(cfg, out var low, out var high));
        Assert.AreEqual(0.35, low);
        Assert.AreEqual(0.65, high);
        cfg["allowUncertain"] = "false";
        cfg["trueThreshold"] = "0.25";
        cfg["enableErrorPort"] = "true";
        Assert.IsTrue(PipelinePortCatalog.TryGetJudgeThresholds(cfg, out _, out high));
        Assert.AreEqual(0.25, high);
        CollectionAssert.AreEqual(new[] { "true", "false", "failed" }, Ids("JUDGE", cfg));
    }

    [TestMethod]
    public void ClassifierArrayPreservesCanonicalLabelAndOrder()
    {
        var cfg = new Dictionary<string, string> { ["choicesJson"] = """[" Bug ", "", "bug", "Feature"]""" };
        CollectionAssert.AreEqual(new[] { "choice:Bug", "choice:Feature", "fallback" }, Ids("classifier", cfg));
    }

    [TestMethod]
    public void CatalogDescribesEveryPaletteKindAndItsDefaultPorts()
    {
        string[] palette = ["subAgent", "mainAgent", "humanGate", "checker", "judge", "scorer", "classifier",
            "codeExec", "httpRequest", "tool", "counter", "condition", "delay", "transform", "eventEmit", "workflow"];
        CollectionAssert.AreEquivalent(palette, PipelinePortCatalog.Components.Select(c => c.Kind).ToArray());
        foreach (var kind in palette)
        {
            var component = PipelinePortCatalog.FindComponent(kind)!;
            CollectionAssert.AreEqual(Ids(kind), component.DefaultOutputPorts.Select(p => p.Id).ToArray());
            CollectionAssert.AreEqual(kind is "mainAgent" or "subAgent" ? new[] { "in", "feedback" } : ["in"], component.InputPorts.ToArray());
            Assert.IsFalse(string.IsNullOrWhiteSpace(component.DisplayName));
            Assert.IsFalse(string.IsNullOrWhiteSpace(component.Category));
            Assert.IsNotEmpty(component.OutputFields);
            Assert.IsTrue(component.OutputFields.All(f => f.Name.Length > 0 && f.Type.Length > 0 && f.Description.Length > 0));
        }
        Assert.IsNull(PipelinePortCatalog.FindComponent("hook"));
    }
}
