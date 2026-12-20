using PuddingPipelineDsl;

namespace PuddingPipelineDslTests;

[TestClass]
[TestCategory("Component.PuddingPipelineDsl")]
[TestCategory("Domain.Governance")]
public sealed class PipelineDocumentValidatorTests
{
    private static readonly PipelineNodeSpec Judge = new() { NodeId = "check", Title = "判断", Kind = "judge" };
    private static readonly PipelineNodeSpec Agent = new() { NodeId = "fix", Title = "修复", Kind = "subAgent" };
    private static readonly PipelineEdgeSpec Edge = new() { EdgeId = "branch", FromNodeId = "check", ToNodeId = "fix", SourcePort = "false" };

    private static PipelineGraphDocument Graph(params PipelineEdgeSpec[] edges) => new()
    {
        GraphId = "branch-test", Title = "分支", Nodes = [Judge, Agent], Edges = edges
    };

    [TestMethod]
    [DataRow("true", "in", true)]
    [DataRow("false", "feedback", true)]
    [DataRow("uncertain", "in", true)]
    [DataRow("rejected", "in", false)]
    [DataRow("true", "other", false)]
    public void TypedEndpointsAreValidated(string source, string target, bool expected)
    {
        var result = PipelineDocumentValidator.Validate(Graph(Edge with { SourcePort = source, TargetPort = target }));
        Assert.AreEqual(expected, result.IsValid);
        if (!expected) StringAssert.Contains(string.Join(" ", result.Errors), "branch");
    }

    [TestMethod]
    public void TypeSpecificFeedbackAndLegacyAgentRejection()
    {
        var back = Edge with { EdgeId = "back", FromNodeId = "fix", ToNodeId = "check", SourcePort = "completed", TargetPort = "feedback" };
        Assert.IsFalse(PipelineDocumentValidator.Validate(Graph(back)).IsValid);
        back = back with { TargetPort = "in", SourcePort = "rejected" };
        Assert.IsFalse(PipelineDocumentValidator.Validate(Graph(back)).IsValid);
        var legacy = back with { SourcePort = null, Outcome = "rejected" };
        Assert.IsTrue(PipelineDocumentValidator.Validate(Graph(Edge, legacy)).IsValid);
        var enabled = Graph(Edge, back) with { Nodes = [Judge, Agent with { Config = new Dictionary<string, string> { ["enableRejectPort"] = "true" } }] };
        Assert.IsTrue(PipelineDocumentValidator.Validate(enabled).IsValid);
    }

    [TestMethod]
    public void JudgeFanoutAndSharedJoinHaveAForwardTopologicalOrder()
    {
        var hold = Agent with { NodeId = "hold" };
        var done = Agent with { NodeId = "done" };
        var doc = Graph(
            Edge with { SourcePort = "false", Outcome = "completed" },
            Edge with { EdgeId = "hold-route", SourcePort = "uncertain", ToNodeId = "hold" },
            Edge with { EdgeId = "direct", SourcePort = "true", ToNodeId = "done" },
            Edge with { EdgeId = "fixed", FromNodeId = "fix", SourcePort = "completed", ToNodeId = "done" },
            Edge with { EdgeId = "approved", FromNodeId = "hold", SourcePort = "completed", ToNodeId = "done" }
        ) with { Nodes = [Judge, Agent, hold, done] };
        var result = PipelineDocumentValidator.Validate(doc);
        Assert.IsTrue(result.IsValid, string.Join(", ", result.Errors));
        Assert.HasCount(4, result.TopologicalOrder);
        Assert.AreEqual("check", result.TopologicalOrder[0]);
        Assert.AreEqual("done", result.TopologicalOrder[^1]);
    }

    [TestMethod]
    [DataRow("branch")]
    [DataRow("")]
    public void DistinctPortRoutesRequireDistinctNonemptyEdgeIds(string id)
    {
        var result = PipelineDocumentValidator.Validate(Graph(Edge, Edge with { EdgeId = id, SourcePort = "true" }));
        Assert.IsFalse(result.IsValid);
        StringAssert.Contains(string.Join(", ", result.Errors), "edgeId");
    }

    [TestMethod]
    public void BuilderUsesTheTargetPortToDistinguishParallelEdges()
    {
        var graph = PipelineGraphBuilder.Create("targets", "targets").AddNode(Judge).AddNode(Agent)
            .Connect("check", "fix", sourcePort: "false")
            .Connect("check", "fix", sourcePort: "false", targetPort: "feedback")
            .Build();
        Assert.AreNotEqual(graph.Edges[0].EdgeId, graph.Edges[1].EdgeId);
    }

    [TestMethod]
    [DataRow(false, 2, false)]
    [DataRow(true, 0, false)]
    [DataRow(true, 1, true)]
    [DataRow(true, 10, true)]
    [DataRow(true, 11, false)]
    public void CyclesRequireAnExplicitBoundedReturn(bool loop, int retries, bool valid)
    {
        var back = Edge with { EdgeId = "return", FromNodeId = "fix", ToNodeId = "check", SourcePort = "failed", IsLoopback = loop, MaxRetries = retries };
        var result = PipelineDocumentValidator.Validate(Graph(Edge, back));
        Assert.AreEqual(valid, result.IsValid);
        if (valid) CollectionAssert.AreEqual(new[] { "check", "fix" }, result.TopologicalOrder.ToArray());
    }

    [TestMethod]
    public void BuilderJsonYamlAndJsRetainTypedEdgeAndSchema()
    {
        const string schema = """{"type":"object","description":"document for users: a # tag","properties":{"id":{"type":"string"}}}""";
        var doc = PipelineGraphBuilder.Create("g", "demo").AddNode(Judge)
            .AddNode(Agent with { OutputSchemaJson = schema })
            .Connect("check", "fix", sourcePort: "false", targetPort: "feedback", isLoopback: true, maxRetries: 4)
            .Build();
        var json = PipelineDslJson.Serialize(doc);
        Assert.DoesNotContain("effectiveSourcePort", json);
        foreach (var source in new[] { json, PipelineYamlConverter.ToYaml(doc), $"export default definePipeline({json});" })
        {
            var result = DeclarativeJsPipelineCompiler.Compile(source);
            Assert.IsTrue(result.Success, string.Join(", ", result.Errors));
            var edge = result.Document!.Edges.Single();
            Assert.AreEqual("false", edge.EffectiveSourcePort);
            Assert.AreEqual("feedback", edge.TargetPort);
            Assert.IsTrue(edge.IsLoopback);
            Assert.AreEqual(4, edge.MaxRetries);
            Assert.AreEqual(schema, result.Document.Nodes[1].OutputSchemaJson);
        }
    }

    [TestMethod]
    [DataRow("judge", "trueThreshold", "0.1")]
    [DataRow("judge", "allowUncertain", "sometimes")]
    [DataRow("scorer", "threshold", "NaN")]
    [DataRow("scorer", "passThreshold", "many")]
    public void InvalidConfigIsReportedEvenOnAnUnwiredNode(string kind, string key, string value)
    {
        var doc = Graph() with { Nodes = [Judge with { Kind = kind, Config = new Dictionary<string, string> { [key] = value } }] };
        Assert.IsFalse(PipelineDocumentValidator.Validate(doc).IsValid);
    }

    [TestMethod]
    [DataRow("""{"nodes":null,"edges":[]}""")]
    [DataRow("""{"nodes":[null],"edges":[]}""")]
    [DataRow("""{"nodes":[{"nodeId":"a","title":"A","kind":"scorer","config":null}],"edges":[]}""")]
    [DataRow("""{"nodes":[{"nodeId":"a","title":"A"}],"edges":[null]}""")]
    [DataRow("""{"nodes":[{"nodeId":"a","title":"A"}],"edges":[{"edgeId":"e","fromNodeId":null,"toNodeId":"a"}]}""")]
    public void MalformedGraphReturnsValidationDiagnostics(string fields)
    {
        var result = DeclarativeJsPipelineCompiler.Compile("{\"graphId\":\"g\",\"title\":\"G\"," + fields[1..]);
        Assert.IsFalse(result.Success);
        Assert.IsNotEmpty(result.Errors);
    }

    [TestMethod]
    [DataRow("false", true)]
    [DataRow("{}", true)]
    [DataRow("[]", false)]
    [DataRow("invalid JSON", false)]
    public void OutputSchemaAcceptsJsonSchemaObjectOrBoolean(string schema, bool expected)
    {
        var doc = Graph() with { Nodes = [Judge with { OutputSchemaJson = schema }] };
        Assert.AreEqual(expected, PipelineDocumentValidator.Validate(doc).IsValid);
    }
}
