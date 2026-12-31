using Microsoft.VisualStudio.TestTools.UnitTesting;
using PuddingPipelineDsl;
using PuddingPipelinePolicy.Contracts;
using PuddingWorkspaceIsolation.Contracts;

namespace PuddingPipelineDslTests;

[TestClass]
[TestCategory("Component.PuddingPipelineDsl")]
[TestCategory("Domain.Governance")]
public sealed class PipelineDslTests
{
    [TestMethod]
    public void Playbooks_CompileWithHumanGatesIndependentReviewerAndIsolatedFanOut()
    {
        var graphs = CollaborationPlaybooks.ForWorkspace("studio").ToDictionary(d => d.GraphId);
        Assert.AreEqual(3, graphs.Count);
        foreach (var doc in graphs.Values)
        {
            var compiled = DeclarativeJsPipelineCompiler.Compile(PipelineDslJson.Serialize(doc), "json");
            Assert.IsTrue(compiled.Success, string.Join(", ", compiled.Errors));
            Assert.AreEqual("studio", doc.WorkspaceId);
            Assert.IsTrue(doc.Nodes.All(n => n.CompletionGate.L2Checker.Enabled &&
                (!n.CompletionGate.RequireL1Pass || n.CompletionGate.L1Checks.Any(c => c.Required))));
            Assert.AreEqual(PipelineApprovalGateMode.ApproveBeforeHandoff, doc.Nodes.Last().ApprovalGateMode);
        }
        Assert.AreEqual(1, graphs[CollaborationPlaybooks.Direct].Nodes.Count);
        var review = graphs[CollaborationPlaybooks.Review].Nodes;
        Assert.AreEqual(PipelineApprovalGateMode.ApproveBeforeHandoff, review[0].ApprovalGateMode);
        Assert.AreNotEqual(review[1].AgentProfile!.Role, review[2].AgentProfile!.Role);
        Assert.AreEqual("readOnly", review[2].PermissionMode);
        var parallel = graphs[CollaborationPlaybooks.Parallel];
        Assert.AreEqual(2, parallel.Edges.Count(e => e.FromNodeId == "split"));
        Assert.AreEqual(2, parallel.Edges.Count(e => e.ToNodeId == "join"));
        Assert.AreEqual(2, parallel.MaxConcurrency);
        Assert.AreEqual(WorkspaceIsolationMode.IsolatePerNode, parallel.DefaultIsolation!.Mode);
    }

    [TestMethod]
    public void BuiltinIssueToCommitTemplate_BuildsValidMultiOutcomeGraphWithMainAgentEscalation()
    {
        var doc = PipelineBuiltinTemplates.CreateIssueToCommitTemplate("default");
        Assert.AreEqual(PipelineIrSchemas.V3_1, doc.SchemaVersion);
        Assert.AreEqual(6, doc.Nodes.Count);
        Assert.AreEqual(6, doc.Edges.Count);
        Assert.AreEqual(PipelineApprovalGateMode.ApproveBeforeHandoff, doc.Nodes[3].ApprovalGateMode);
        Assert.AreEqual(PipelineApprovalGateMode.ApproveBeforeStart, doc.Nodes[4].ApprovalGateMode);
        Assert.AreEqual(PipelineNodeKinds.MainAgent, doc.Nodes[5].Kind);
        Assert.IsTrue(doc.Edges.Any(e => e.FromNodeId == "code-review" && e.ToNodeId == "fix-code" && e.Outcome == PipelineEdgeOutcomes.Rejected));
        Assert.IsTrue(doc.Edges.Any(e => e.FromNodeId == "fix-code" && e.ToNodeId == "main-agent-triage" && e.Outcome == PipelineEdgeOutcomes.Failed));

        var json = PipelineDslJson.Serialize(doc);
        var recompiled = DeclarativeJsPipelineCompiler.Compile(json, "json");
        Assert.IsTrue(recompiled.Success, string.Join("; ", recompiled.Errors));
        Assert.AreEqual(6, recompiled.Document!.Nodes.Count);
    }

    [TestMethod]
    public void YamlConverter_RoundTripsFullWorkflowWithHooksAndOutcomes()
    {
        var doc = PipelineBuiltinTemplates.CreateIssueToCommitTemplate("default");
        var yaml = PipelineYamlConverter.ToYaml(doc);
        StringAssert.Contains(yaml, "graphId: template-issue-to-commit");
        StringAssert.Contains(yaml, "outcome: rejected");
        StringAssert.Contains(yaml, "kind: mainAgent");

        var compiled = DeclarativeJsPipelineCompiler.Compile(yaml, "auto");
        Assert.IsTrue(compiled.Success, string.Join("; ", compiled.Errors));
        Assert.AreEqual(doc.GraphId, compiled.Document!.GraphId);
        Assert.AreEqual(doc.Nodes.Count, compiled.Document.Nodes.Count);
        Assert.AreEqual(doc.Edges.Count, compiled.Document.Edges.Count);
        Assert.IsTrue(compiled.Document.Edges.Any(e => e.Outcome == PipelineEdgeOutcomes.Rejected && e.MaxRetries == 3));
    }

    [TestMethod]
    public void BuiltinMainAgentDirectTemplate_CompilesAndRoundTripsYaml()
    {
        var doc = PipelineBuiltinTemplates.CreateMainAgentDirectTemplate("default");
        Assert.AreEqual(1, doc.Nodes.Count);
        Assert.AreEqual(PipelineNodeKinds.MainAgent, doc.Nodes[0].Kind);
        Assert.AreEqual(1, doc.Nodes[0].Hooks.Count);
        Assert.AreEqual("workflow.main_agent.completed", doc.Nodes[0].Hooks[0].EventType);

        var yaml = PipelineYamlConverter.ToYaml(doc);
        var compiled = DeclarativeJsPipelineCompiler.Compile(yaml, "yaml");
        Assert.IsTrue(compiled.Success, string.Join("; ", compiled.Errors));
        Assert.AreEqual("workflow.main_agent.completed", compiled.Document!.Nodes[0].Hooks[0].EventType);
    }

    [TestMethod]
    public void DeclarativeJsCompiler_CompilesJsModuleToValidJsonIr()
    {
        const string jsDsl = """
            // 自定义研发流水线
            export default definePipeline({
              graphId: 'custom-js-pipe',
              title: 'JS 声明式流水线',
              defaultIsolation: {
                mode: 'isolatePerNode',
                fallbackMode: 'directoryWeakIsolation',
              },
              nodes: [
                {
                  nodeId: 'plan',
                  title: '规划',
                  kind: 'subAgent',
                  approvalGateMode: 'auto',
                },
                {
                  nodeId: 'implement',
                  title: '编码实现',
                  kind: 'subAgent',
                  permissionMode: 'explicitWrite',
                  approvalGateMode: 'approveBeforeHandoff',
                },
              ],
              edges: [
                { edgeId: 'e1', fromNodeId: 'plan', toNodeId: 'implement' },
              ],
            });
            """;

        var result = DeclarativeJsPipelineCompiler.Compile(jsDsl, "js");
        Assert.IsTrue(result.Success, string.Join("; ", result.Errors));
        Assert.AreEqual("custom-js-pipe", result.Document!.GraphId);
        Assert.AreEqual(WorkspaceIsolationMode.IsolatePerNode, result.Document.DefaultIsolation.Mode);
        Assert.AreEqual(PipelineApprovalGateMode.ApproveBeforeHandoff, result.Document.Nodes[1].ApprovalGateMode);
    }

    [TestMethod]
    public void DeclarativeJsCompiler_RejectsEvalAndExecutableCodeFailClosed()
    {
        const string malicious = """
            export default definePipeline({
              graphId: 'evil',
              title: eval('process.exit(1)'),
              nodes: [{ nodeId: 'a', title: 'A' }],
              edges: []
            })
            """;

        var result = DeclarativeJsPipelineCompiler.Compile(malicious, "js");
        Assert.IsFalse(result.Success);
        StringAssert.Contains(result.Errors[0], "禁止");
    }

    [TestMethod]
    public void Validator_RejectsForwardCycleButAllowsBoundedRejectedFeedback()
    {
        const string cyclicJson = """
            {
              "graphId": "cyclic",
              "title": "环图",
              "nodes": [
                { "nodeId": "a", "title": "A" },
                { "nodeId": "b", "title": "B" }
              ],
              "edges": [
                { "edgeId": "e1", "fromNodeId": "a", "toNodeId": "b", "outcome": "completed" },
                { "edgeId": "e2", "fromNodeId": "b", "toNodeId": "a", "outcome": "completed" }
              ]
            }
            """;

        var cyclic = DeclarativeJsPipelineCompiler.Compile(cyclicJson, "json");
        Assert.IsFalse(cyclic.Success);
        Assert.IsTrue(cyclic.Errors.Any(e => e.Contains("环")));

        const string feedbackJson = """
            {
              "graphId": "feedback",
              "title": "审查打回闭环",
              "nodes": [
                { "nodeId": "fix", "title": "修复" },
                { "nodeId": "review", "title": "审查" }
              ],
              "edges": [
                { "edgeId": "e1", "fromNodeId": "fix", "toNodeId": "review", "outcome": "completed" },
                { "edgeId": "e2", "fromNodeId": "review", "toNodeId": "fix", "outcome": "rejected", "maxRetries": 3 }
              ]
            }
            """;

        var feedback = DeclarativeJsPipelineCompiler.Compile(feedbackJson, "json");
        Assert.IsTrue(feedback.Success, string.Join("; ", feedback.Errors));
    }
}
