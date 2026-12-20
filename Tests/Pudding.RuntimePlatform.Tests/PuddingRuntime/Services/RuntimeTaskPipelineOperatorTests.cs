using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PuddingCode.Abstractions;
using PuddingPipelineDsl;
using PuddingRuntime.Services.Pipelines;

namespace PuddingRuntimeTests.Services;

[TestClass]
[TestCategory("Component.PuddingRuntime")]
public sealed class RuntimeTaskPipelineOperatorTests
{
    [TestMethod]
    [DataRow("red", "choice:Red")]
    [DataRow("other_", "fallback")]
    public async Task ClassifierAsksConfiguredChoicesAndMapsActualAnswer(string answer, string expected)
    {
        var jev = new ChoiceService(answer);
        var runner = new RuntimeTaskPipelineNodeAgentRunner(null!, null!, NullLogger<RuntimeTaskPipelineNodeAgentRunner>.Instance, jev);
        var result = await runner.EvaluateOperatorNodeAsync(new()
        {
            WorkspaceId = "ws", RunId = "run", InputText = "input",
            Node = new PipelineNodeSpec { NodeId = "c", Title = "分类", Kind = "classifier",
                Config = new Dictionary<string,string> { ["choicesJson"] = """["Red","other"]""" } }
        });
        CollectionAssert.AreEquivalent(new[] { "Red", "other", "other_" }, jev.Options);
        Assert.IsTrue(result.Succeeded);
        Assert.AreEqual(expected, result.FiredPort);
        StringAssert.Contains(result.OutputJson, expected);
    }

    private sealed class ChoiceService(string choice) : IJevDecisionService
    {
        public string[] Options { get; private set; } = [];
        public Task<JevDecisionResult> DecideAsync(JevDecisionRequest request, CancellationToken ct = default)
        {
            Options = request.Questions.Single().ChoiceCriteria!.Keys.ToArray();
            return Task.FromResult(new JevDecisionResult { Model = "fixture", Answers = new Dictionary<string,JevAnswer>
            {
                ["result"] = new() { Name = "result", Type = "choice", Choice = choice, Confidence = .9 }
            } });
        }
    }
}
