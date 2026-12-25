using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PuddingCode.Configuration;
using PuddingCode.Runtime;
using PuddingCode.Tasks;
using PuddingCode.Tools;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Tasks;
using PuddingRuntime.Services.AgentTools;
using PuddingRuntime.Services.TaskTools;

namespace PuddingPlatformTests.Services;

public sealed partial class TaskCrewAgentServiceTests
{
    private static ToolExecutionRequest Heartbeat(string call, object args) => new()
    {
        ToolCallId = call,
        ArgumentsJson = JsonSerializer.Serialize(args, ManageAgentsActionExecutor.Wire),
        Context = new()
        {
            WorkspaceId = "ws", AgentInstanceId = "lead", SessionId = "heartbeat",
            PermissionEvidence = new(call, "allowed"),
            ExecutionIdentity = new()
            {
                Kind = RuntimeExecutionKind.ConversationTurn, ConversationId = "heartbeat",
                RunId = "run", TraceId = null, VerifiedWebUserId = null
            }
        }
    };

    private async Task<ToolExecutionResult> AssignAsync(string id)
    {
        var tool = new ManageTasksTool(new WorkspaceTaskAdminService(_factory, agents: _files),
            Options.Create(new WorkspaceTaskFeatureOptions { Enabled = true }), NullLogger<ManageTasksTool>.Instance, _service);
        return await tool.ExecuteAsync(Heartbeat("assign", new
        {
            action = "assign", task_id = _task, expected_version = 1, agent_id = id
        }));
    }

    [TestMethod]
    [DataRow("template_id", "dev")]
    [DataRow("clone_from_agent_id", "lead")]
    public async Task HeartbeatSpawnCanAssignWithSystemOwner(string source, string value)
    {
        await using var db = await _factory.CreateDbContextAsync();
        await db.WorkspaceTasks.ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, WorkspaceTaskStatus.Ready));
        var worker = new Dictionary<string, string> { ["name"] = "Dev", ["role_tag"] = "coder", [source] = value };
        var spawn = await new ManageAgentsTool(_service).ExecuteAsync(Heartbeat("spawn", new
        {
            action = "batch_spawn", bound_task_id = _task, operation_id = "create", workers = new[] { worker }
        }));
        Assert.IsTrue(spawn.Success, spawn.Error);
        var id = JsonSerializer.Deserialize<JsonElement>(spawn.Output)
            .GetProperty("spawned")[0].GetProperty("agent_id").GetString()!;
        var assigned = await AssignAsync(id);
        Assert.IsTrue(assigned.Success, assigned.Error);
        var manifest = await _service.ReadCallerAsync("ws", id, default);
        Assert.AreEqual(TaskInstructionEnvelope.FromSystemId, manifest!.Crew!.OwnerId);
        Assert.IsNull(manifest.CliBinding);
        Assert.AreEqual(id, (await db.TaskAssignmentAttempts.SingleAsync()).AgentId);
    }

    [TestMethod]
    public async Task MissingCrewOwnerCannotBeAssignedOrReplayed()
    {
        var id = await FirstWorker();
        var manifest = (await _service.ReadCallerAsync("ws", id, default))!;
        Assert.AreEqual("user", manifest.Crew!.OwnerId);
        var path = Path.Combine(PuddingDataPaths.FromRoot(_root).AgentInstanceRoot(id), "manifest.json");
        await AtomicFileWriter.WriteJsonAsync(path, manifest with { Crew = manifest.Crew with { OwnerId = null } },
            JsonSerializerOptions.Web);

        await using var db = await _factory.CreateDbContextAsync();
        await db.WorkspaceTasks.ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, WorkspaceTaskStatus.Ready));
        var assigned = await AssignAsync(id);
        Assert.IsFalse(assigned.Success, "缺少 OwnerId 的队员不应被指派。");
        StringAssert.Contains(assigned.Error!, "task.state_conflict");
        Assert.IsFalse(await db.TaskAssignmentAttempts.AnyAsync());
        var replay = await new ManageAgentsTool(_service).ExecuteAsync(Heartbeat("retry", new
        {
            action = "batch_spawn", bound_task_id = _task, operation_id = "create", workers = Spawn.Workers
        }));
        Assert.IsFalse(replay.Success);
        var error = JsonSerializer.Deserialize<JsonElement>(replay.Error!).GetProperty("error");
        Assert.AreEqual("OwnerUnavailable", error.GetProperty("code").GetString());
        StringAssert.Contains(error.GetProperty("message").GetString()!, "重新创建");
    }

    [TestMethod]
    public async Task SystemSpawnReplaysWithStableOwner()
    {
        var system = new CrewPrincipal("ws", TaskInstructionEnvelope.FromSystemId, null);
        var first = await _service.SpawnAsync(system, _task, "create", Spawn.Workers!, default);
        var replay = await _service.SpawnAsync(system, _task, "create", Spawn.Workers!, default);
        Assert.IsTrue(replay.IdempotentReplay);
        Assert.AreEqual(first.Spawned[0].AgentId, replay.Spawned[0].AgentId);
        var manifest = await _service.ReadCallerAsync("ws", replay.Spawned[0].AgentId, default);
        Assert.AreEqual(TaskInstructionEnvelope.FromSystemId, manifest!.Crew!.OwnerId);
    }

    [TestMethod]
    public async Task SystemOwnerDoesNotGrantPersonalCliAccess()
    {
        var cli = new CrewWorker { Name = "CLI", RoleTag = "coder", CliDriver = "codex" };
        var denied = await Assert.ThrowsExactlyAsync<CrewException>(() =>
            _executor.ExecuteAsync(Spawn with { Workers = [cli] }, "ws", "lead", default));
        Assert.AreEqual(CrewError.Forbidden, denied.Code);
        Assert.IsEmpty(await _service.ListAsync("ws", _task, true, default));
    }

    [TestMethod]
    [DataRow("unknown", null)]
    [DataRow("lead", " ")]
    public async Task UnknownCrewOwnerFailsBeforePublication(string caller, string? actor)
    {
        var denied = await Assert.ThrowsExactlyAsync<CrewException>(() =>
            _service.SpawnAsync(new("ws", caller, actor), _task, "create", Spawn.Workers!, default));
        Assert.AreEqual(CrewError.OwnerUnavailable, denied.Code);
        Assert.IsEmpty(await _service.ListAsync("ws", _task, true, default));
        await using var db = await _factory.CreateDbContextAsync();
        Assert.IsFalse(await db.EventOutbox.AnyAsync(e => e.Kind == "agent.spawned"));
    }
}
