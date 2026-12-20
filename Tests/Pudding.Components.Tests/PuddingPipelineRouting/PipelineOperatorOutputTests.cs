using PuddingPipelineRouting;

namespace PuddingPipelineRoutingTests;

[TestClass]
[TestCategory("Component.PuddingPipelineRouting")]
[TestCategory("Domain.Governance")]
public sealed class PipelineOperatorOutputTests
{
    [TestMethod]
    [DataRow(0.35, "false")]
    [DataRow(0.5, "uncertain")]
    [DataRow(0.65, "true")]
    public void JudgeUsesClosedOuterBounds(double probability, string expected)
    {
        var result = PipelineOperatorOutput.Judge(new Dictionary<string, string>(), probability, 0.9, "checked");
        Assert.AreEqual(expected, result.FiredPort);
        Assert.AreEqual(expected, result.Output.GetProperty("verdict").GetString());
    }

    [TestMethod]
    public void BinaryJudgeAndInvalidInputs()
    {
        Assert.AreEqual("false", PipelineOperatorOutput.Judge(new Dictionary<string, string> { ["allowUncertain"] = "false" }, 0.5).FiredPort);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => PipelineOperatorOutput.Judge(new Dictionary<string, string>(), double.NaN));
    }

    [TestMethod]
    public void ScorerEmitsNumberWithoutAThresholdAndUsesLegacyAlias()
    {
        var config = new Dictionary<string, string>();
        var raw = PipelineOperatorOutput.Scorer(config, 2.5);
        Assert.AreEqual("completed", raw.FiredPort);
        Assert.AreEqual(System.Text.Json.JsonValueKind.Null, raw.Output.GetProperty("passed").ValueKind);
        config["passThreshold"] = "2.5";
        Assert.AreEqual("pass", PipelineOperatorOutput.Scorer(config, 2.5).FiredPort);
        config["threshold"] = "3";
        Assert.AreEqual("belowThreshold", PipelineOperatorOutput.Scorer(config, 2.5).FiredPort);
    }

    [TestMethod]
    [DataRow(" BUG ", "choice:Bug")]
    [DataRow("other", "fallback")]
    [DataRow(null, "fallback")]
    public void ClassifierUsesConfiguredSpellingOrFallback(string? choice, string expected)
    {
        var result = PipelineOperatorOutput.Classifier(new Dictionary<string, string> { ["choicesJson"] = """["Bug","Feature"]""" }, choice);
        Assert.AreEqual(expected, result.FiredPort);
        Assert.AreEqual(expected, result.Output.GetProperty("port").GetString());
    }
}
