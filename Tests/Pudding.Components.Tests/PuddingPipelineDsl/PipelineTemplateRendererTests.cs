using System.Text.Json;
using PuddingPipelineDsl;

namespace PuddingPipelineDslTests;

[TestClass]
[TestCategory("Component.PuddingPipelineDsl")]
[TestCategory("Domain.Governance")]
public sealed class PipelineTemplateRendererTests
{
    private static readonly PipelineExpressionContext Context = new()
    {
        Input = JsonSerializer.Deserialize<JsonElement>("""{"ok":true,"absentValue":null,"path":"a || b","tag":"{{runId}}"}"""),
        Outputs = new Dictionary<string, JsonElement>
        {
            ["fix-code"] = JsonSerializer.Deserialize<JsonElement>("""{"files":["a.cs","b.cs"],"score":4.75,"a.b":"quoted key"}""")
        },
        Upstream = "up", RunId = "r1", NodeId = "n1"
    };

    [TestMethod]
    public void RendersNestedTypedValuesWithoutExpandingTheirContents()
    {
        const string template = """{{runId}}/{{nodeId}} {{ upstream }} {{outputs.fix-code.files[1]}} {{outputs["fix-code"]["a.b"]}} {{input.tag}} {{input.missing}}""";
        Assert.AreEqual("r1/n1 up b.cs quoted key {{runId}} ", PipelineTemplateRenderer.Render(template, Context));
        Assert.AreEqual("""["a.cs","b.cs"]""", PipelineTemplateRenderer.Render("{{outputs.fix-code.files}}", Context));
    }

    [TestMethod]
    [DataRow("outputs.fix-code.files[-1]")]
    [DataRow("outputs.fix-code.files[99]")]
    [DataRow("outputs.fix-code.files[12345678901234567890]")]
    [DataRow("outputs.unknown")]
    [DataRow("input.ok.name")]
    [DataRow("input.ok trailing")]
    public void MissingOrMalformedPathsReturnUndefined(string path)
    {
        Assert.IsFalse(PipelineTemplateRenderer.TryResolveValue(path, Context, out var result));
        Assert.AreEqual(JsonValueKind.Undefined, result.ValueKind);
    }

    [TestMethod]
    [DataRow("outputs.fix-code.score >= 4.75 && outputs.fix-code.score < 5", true)]
    [DataRow("outputs.fix-code.score > 4 && outputs.fix-code.score <= 4", false)]
    [DataRow("input.ok == true && input.ok != 'true'", true)]
    [DataRow("input.path contains ' || ' && startsWith(input.path, 'a ')", true)]
    [DataRow("contains(outputs.fix-code.files, 'b.cs')", true)]
    [DataRow("exists(input.absentValue) && input.absentValue == null", true)]
    [DataRow("exists(input.missing) || input.missing != null", false)]
    [DataRow("true || false && false", true)]
    [DataRow("(true || false) && false", false)]
    [DataRow("true || badCall()", false)]
    [DataRow("""true || input["\q"]""", false)]
    [DataRow("true || (", false)]
    [DataRow("input.ok; true", false)]
    [DataRow("input.ok &&", false)]
    public void ConditionsConsumeTheWholeExpression(string condition, bool expected) =>
        Assert.AreEqual(expected, PipelineTemplateRenderer.EvaluateCondition(condition, Context));
}
