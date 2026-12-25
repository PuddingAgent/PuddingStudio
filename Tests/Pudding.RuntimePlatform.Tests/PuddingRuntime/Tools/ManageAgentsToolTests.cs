using System.Text.Json;
using PuddingCode.Configuration;
using PuddingCode.Tasks;
using PuddingCode.Runtime;
using PuddingCode.Tools;
using PuddingRuntime.Services.AgentTools;

namespace PuddingRuntimeTests.Tools;

[TestClass]
[TestCategory("Component.PuddingRuntime")]
public sealed class ManageAgentsToolTests
{
    private sealed class Crew : ITaskCrewAgentService
    {
        internal AgentInstanceManifest Caller = new()
        {
            WorkspaceId = "ws", AgentInstanceId = "leader",
            Capabilities = new() { AllowedToolIds = ["cap-manage-agents"] }
        };
        internal int Writes;
        public Task<ResidentAgent[]> ListResidentsAsync(CrewPrincipal who, CancellationToken ct) =>
            Task.FromResult(Array.Empty<ResidentAgent>());
        public Task<ResidentCreated> CreateResidentAsync(CrewPrincipal who, string operationId, ResidentProfile profile,
            string? templateId, CancellationToken ct) => throw new AssertFailedException("Unexpected create");
        public Task<ResidentAgent> UpdateResidentAsync(CrewPrincipal who, string target, ResidentProfile profile,
            bool? allowManage, CancellationToken ct) => throw new AssertFailedException("Unexpected update");
        public Task<ResidentAgent> SetResidentStateAsync(CrewPrincipal who, string target, bool enabled, CancellationToken ct)
            => throw new AssertFailedException("Unexpected state change");
        public Task<ResidentAgent> ArchiveResidentAsync(CrewPrincipal who, string target, long? expectedRevision, CancellationToken ct)
            => throw new AssertFailedException("Unexpected archive");

        public Task<AgentInstanceManifest?> ReadCallerAsync(string workspace, string id, CancellationToken ct)
            => Task.FromResult<AgentInstanceManifest?>(Caller);

        public Task<CrewSpawnResult> SpawnAsync(CrewPrincipal who, string task, string op, CrewWorker[] workers, CancellationToken ct)
        {
            Assert.AreEqual(new CrewPrincipal("ws", "leader", null), who);
            Writes++;
            return Task.FromResult(new CrewSpawnResult(op, task, false, []));
        }

        public Task<CrewReclaimResult> ReclaimAsync(CrewPrincipal who, string? task, string[]? ids, string reason, bool force, CancellationToken ct)
        {
            Writes++;
            return Task.FromResult(new CrewReclaimResult([], []));
        }

        public Task<CrewAgent[]> ListAsync(string workspace, string task, bool includeReclaimed, CancellationToken ct)
            => Task.FromResult(Array.Empty<CrewAgent>());
        public Task<CrewTemplate[]> TemplatesAsync(CrewPrincipal who, string kind, CancellationToken ct)
            => Task.FromResult(Array.Empty<CrewTemplate>());
    }

    private const string Spawn = """
        {"action":"batch_spawn","bound_task_id":"t","operation_id":"op","workers":[{"name":"dev","role_tag":"coder","template_id":"general","count":2}]}
        """;
    private static Task<ToolExecutionResult> Call(Crew crew, string json, string? evidence = "allowed",
        RuntimeExecutionIdentity? identity = null) =>
        new ManageAgentsTool(crew).ExecuteAsync(new()
        {
            ToolCallId = "call", ArgumentsJson = json, Context = new()
            {
                WorkspaceId = "ws", SessionId = "s", AgentInstanceId = "leader", ExecutionIdentity = identity,
                PermissionEvidence = evidence == null ? null : new("call", evidence)
            }
        });

    private static void Fails(string code, ToolExecutionResult result)
    {
        Assert.IsFalse(result.Success, result.Output);
        Assert.AreEqual(code, JsonDocument.Parse(result.Error!).RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [TestMethod]
    public void ApiPublishesTheNestedWorkerSchema()
    {
        var descriptor = new ManageAgentsTool(new Crew()).Descriptor;
        var parameters = ToolDescriptorFactory.Create(typeof(ManageAgentsTool), typeof(ManageAgentsArgs)).Parameters;
        Assert.AreEqual(parameters.RawJsonSchema!.Value.GetRawText(), descriptor.Parameters.RawJsonSchema!.Value.GetRawText());
        var properties = parameters.RawJsonSchema!.Value.GetProperty("properties");
        CollectionAssert.AreEquivalent(parameters.Properties.Select(p => p.Name).ToArray(),
            properties.EnumerateObject().Select(p => p.Name).ToArray());
        Assert.AreEqual(3, properties.GetProperty("workers").GetProperty("items").GetProperty("oneOf").GetArrayLength());
    }

    [TestMethod]
    public async Task LivePermissionAndTrustedIdentity()
    {
        var crew = new Crew();
        var result = await Call(crew, Spawn);
        Assert.IsTrue(result.Success, result.Error);
        StringAssert.Contains(result.Output!, "\"idempotent_replay\":false");
        Assert.DoesNotContain("telemetry", result.Output!);
        Fails("Forbidden", await Call(crew, Spawn, "denied"));
        Fails("Forbidden", await Call(crew, Spawn, null));
        foreach (var field in new[] { "workspace_id", "actor_id", "caller_agent_id" })
            Fails("Forbidden", await Call(crew, "{\"" + field + "\":null," + Spawn[1..]));
        crew.Caller = crew.Caller with { Capabilities = new() };
        Fails("Forbidden", await Call(crew, Spawn));
        Assert.AreEqual(1, crew.Writes);
    }

    [TestMethod]
    public async Task RejectsWorkerIdentityOverridesBeforeCreatingAnyMember()
    {
        var crew = new Crew();
        foreach (var field in new[] { "workspace_id", "actor_id", "caller_agent_id" })
            Fails("Forbidden", await Call(crew, Spawn.Replace("[{", "[{\"" + field + "\":null,")));
        Fails("InvalidRequest", await Call(crew, Spawn.Replace("[{", """[{"is_enabled":true,""")));
        Assert.AreEqual(0, crew.Writes);
    }

    [TestMethod]
    public async Task TaskBoundCannotSpawnOrReclaimEvenWithForgedGrant()
    {
        var crew = new Crew();
        crew.Caller = crew.Caller with { Lifecycle = "TaskBound", BoundTaskId = "t" };
        Fails("Forbidden", await Call(crew, Spawn));
        Fails("Forbidden", await Call(crew, """{"action":"batch_reclaim","bound_task_id":"t","reason":"done"}"""));
        Assert.AreEqual(0, crew.Writes);
    }

    [TestMethod]
    public async Task ResidentsRequireLiveGrantAndMainTurn()
    {
        const string list = """{"action":"list_resident"}""";
        var crew = new Crew();
        Assert.IsTrue((await Call(crew, list)).Success);
        Fails("Forbidden", await Call(crew, list, identity: new()
        {
            Kind = RuntimeExecutionKind.SubAgent, ConversationId = "c", RunId = "sub", TraceId = null
        }));
        foreach (var key in new[] { "workspace_id", "actor_id", "caller_agent_id" })
            Fails("Forbidden", await Call(crew, $$"""{"action":"list_resident","{{key}}":null}"""));
        crew.Caller = crew.Caller with { Capabilities = new() };
        Fails("Forbidden", await Call(crew, list));
        Fails("Forbidden", await Call(crew, """{"action":"create_resident","display_name":"a","operation_id":"op"}"""));
    }

    [TestMethod]
    public async Task ResidentActionsRejectMixedOrUnadvertisedInputs()
    {
        var crew = new Crew();
        foreach (var json in new[]
        {
            """{"action":"list_resident","bound_task_id":"t"}""",
            """{"action":"list_resident","workers":[]}""",
            """{"action":"list_templates","display_name":"a"}""",
            """{"action":"create_resident","display_name":"a"}""",
            """{"action":"create_resident","operation_id":"new","display_name":" "}""",
            """{"action":"create_resident","operation_id":"new","display_name":"a","allow_manage":true}""",
            """{"action":"update_resident","target_agent_id":"a"}""",
            """{"action":"update_resident","target_agent_id":"a","description":"x","system_prompt":"oops"}""",
            """{"action":"update_resident","target_agent_id":"a","allow_manage":true,"channel_ids":[]}""",
            """{"action":"set_resident_state","target_agent_id":"a","state":"unfreeze"}""",
            """{"action":"archive_resident","target_agent_id":"a","expected_revision":-1}""",
            """{"action":"archive_resident","target_agent_id":"a","model_id":"m"}""",
            """{"action":"delete_resident","target_agent_id":"a"}"""
        }) Fails("InvalidRequest", await Call(crew, json));
        Assert.AreEqual(0, crew.Writes);
    }

    [TestMethod]
    public async Task InvalidBatchesNeverReachWriter()
    {
        var crew = new Crew();
        foreach (var json in new[]
        {
            Spawn.Replace("coder", "owner"), Spawn.Replace("2", "17"),
            Spawn.Replace("\"template_id\"", "\"cli_driver\":\"codex\",\"template_id\""),
            Spawn.Replace("general", ""), Spawn.Replace("\"op\"", "null"),
            Spawn.Replace("2}", "16},{\"name\":\"x\",\"role_tag\":\"planner\",\"template_id\":\"g\",\"count\":16},{\"name\":\"y\",\"role_tag\":\"verifier\",\"cli_driver\":\"codex\"}"),
            """{"action":"batch_reclaim","bound_task_id":"t","agent_ids":["a"],"reason":"done"}""",
            """{"action":"batch_reclaim","agent_ids":[]}"""
        }) Fails("InvalidRequest", await Call(crew, json));
        Assert.AreEqual(0, crew.Writes);
    }
}
