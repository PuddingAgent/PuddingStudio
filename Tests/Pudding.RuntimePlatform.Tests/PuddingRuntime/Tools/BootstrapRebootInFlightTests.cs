using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Goals;
using PuddingCode.Runtime;
using PuddingCode.Scheduling;
using PuddingCode.Tasks;
using PuddingCode.Tools;
using PuddingRuntime.Services.Tools;

namespace PuddingRuntimeTests.Tools;

[TestClass]
[TestCategory("Component.PuddingRuntime")]
public sealed class BootstrapRebootInFlightTests
{
    private const string Workspace = "test-workspace";
    private const string RequestId = "00000000-1111-2222-3333-444444444444";
    private readonly Mock<IAgentAvailabilityProjectionStore> _availability = new(MockBehavior.Strict);
    private readonly Mock<IFleetStatusReader> _fleet = new(MockBehavior.Strict);
    private readonly Mock<ISubAgentRunStore> _children = new();
    private readonly Mock<IGoalQueryService> _goals = new();
    private readonly List<(string Path, string Body)> _requests = [];
    private static readonly ToolExecutionContext Context = new()
    {
        WorkspaceId = Workspace, AgentInstanceId = "caller", SessionId = "session",
        ExecutionIdentity = new()
        {
            Kind = RuntimeExecutionKind.ConversationTurn, ConversationId = "session",
            TurnId = "turn", RunId = "run", TraceId = null,
        },
    };

    private static FleetAgentStatus Agent(string id, string driver, string status)
        => new(id, id, "Resident", status, null, null, null, null, [], null, driver, null, null, null);

    private static AgentAvailabilitySnapshot Snapshot(string agent = "peer")
        => AgentAvailabilitySnapshot.Unknown(Workspace, agent, DateTimeOffset.UtcNow) with
        {
            ValidUntilUtc = DateTimeOffset.UtcNow.AddMinutes(1),
            State = AgentAvailabilityState.Busy, ActivityReason = AgentActivityReason.RuntimeExecution,
            ActiveTurnId = "turn", ActiveExecutionId = "run",
        };

    private static GoalSnapshot Goal(GoalPhase phase) => new()
    {
        GoalRunId = "goal", WorkspaceId = Workspace, ConversationId = "session", AgentInstanceId = "caller",
        Phase = phase, Objective = "test", ObjectiveVersion = 1, MaxIterations = 1, IterationsStarted = 1,
        IterationsSettled = 0, ActivationEpoch = 1, AggregateVersion = 1,
        CreatedAtUtc = DateTimeOffset.UtcNow, UpdatedAtUtc = DateTimeOffset.UtcNow,
    };

    private void SetFleet(string cliStatus) =>
        _fleet.Setup(f => f.ReadWorkspaceAsync(new FleetReadScope(Workspace, "caller", null, false),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FleetStatusSnapshot(
                [Agent("caller", "builtin", "busy"), Agent("peer", "codex", cliStatus)], null, DateTimeOffset.UtcNow));

    private void SetProjection(AgentAvailabilitySnapshot snapshot) =>
        _availability.Setup(a => a.GetAsync(Workspace, snapshot.AgentId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(snapshot);

    [TestInitialize]
    public void Initialize()
    {
        SetFleet("idle");
        SetProjection(Snapshot("caller"));
        SetProjection(AgentAvailabilitySnapshot.Unknown(Workspace, "peer", DateTimeOffset.UtcNow));
    }

    // Exercise the public JSON tool boundary against a temporary loopback receiver only.
    private async Task<JsonElement> ExecuteAsync(string args = "{}", bool guardian = true)
    {
        var root = Directory.CreateTempSubdirectory("eff7-");
        try
        {
            var paths = PuddingDataPaths.FromRoot(root.FullName);
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.Services.AddSingleton(paths);
            builder.Services.AddSingleton<IRuntimeControlService>(new RuntimeControlService());
            builder.Services.AddSingleton(_fleet.Object);
            builder.Services.AddSingleton(_availability.Object);
            builder.Services.AddSingleton(_children.Object);
            builder.Services.AddScoped(_ => _goals.Object);
            builder.Services.AddSingleton<BootstrapRebootTool>();
            await using var app = builder.Build();
            app.Urls.Add("http://127.0.0.1:0");
            app.Run(async http =>
            {
                using var reader = new StreamReader(http.Request.Body);
                _requests.Add((http.Request.Path.Value!, await reader.ReadToEndAsync()));
                http.Response.StatusCode = StatusCodes.Status202Accepted;
                await http.Response.WriteAsync("stub");
            });
            await app.StartAsync();
            var port = new Uri(app.Urls.Single()).Port;
            Directory.CreateDirectory(paths.ConfigRoot);
            await File.WriteAllTextAsync(paths.SystemConfigFile("system.json"), JsonSerializer.Serialize(new
            {
                desktop = new
                {
                    core = new { controlToken = "local-test-only" },
                    guardian = new { enabled = guardian, httpPort = guardian ? port : 8200 },
                    bootstrap = new { httpPort = guardian ? 8199 : port },
                },
            }));

            var tool = app.Services.GetRequiredService<BootstrapRebootTool>();
            var result = await tool.ExecuteAsync(new() { ToolCallId = "tool", Context = Context, ArgumentsJson = args });
            Assert.IsTrue(result.Success, result.Error);
            return JsonSerializer.Deserialize<JsonElement>(result.Output);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private void AssertBlocked(JsonElement result, string reason)
    {
        Assert.AreEqual("failed", result.GetProperty("status").GetString());
        var error = result.GetProperty("error").GetString()!;
        StringAssert.Contains(error, reason);
        StringAssert.Contains(error, "延后");
        StringAssert.Contains(error, "force=true");
        Assert.IsEmpty(_requests);
    }

    [TestMethod]
    public void OptionalCheckArgumentsAreExposedToToolCallers()
    {
        var schema = ToolDescriptorFactory.BuildParameterSchema(typeof(BootstrapRebootArgs));
        Assert.IsEmpty(schema.Required);
        Assert.AreEqual("boolean", schema.Properties.Single(p => p.Name == "force").Type);
        Assert.AreEqual("array", schema.Properties.Single(p => p.Name == "changed_paths").Type);
    }

    [TestMethod]
    public async Task BusyCliBlocksBeforePostEvenWithoutFreshProjection()
    {
        SetFleet("busy");
        AssertBlocked(await ExecuteAsync(), "CLI");
    }

    [TestMethod]
    [DataRow("restart", "desktop-build")]
    [DataRow("rollback", "desktop-build")]
    [DataRow("stop", "desktop-build")]
    [DataRow("build", "restart-only")]
    public async Task InterruptingActionsCheckPeerExecution(string action, string deploymentMode)
    {
        SetProjection(Snapshot());
        AssertBlocked(await ExecuteAsync(JsonSerializer.Serialize(new { action, deploymentMode, target = "desktop" })),
            "其他智能体");
    }

    [TestMethod]
    public async Task CallerChildBlocksAlsoOnDesktopFallback()
    {
        SetProjection(Snapshot("caller") with
        {
            ActivityReason = AgentActivityReason.WaitingSubAgent, ActiveSubAgentRunId = "child",
        });
        AssertBlocked(await ExecuteAsync(guardian: false), "子代理");
    }

    [TestMethod]
    public async Task ChildOfCurrentTurnBlocksBeforeProjectionRefresh()
    {
        _children.Setup(s => s.GetRunningCountByParentTurnAsync("turn", It.IsAny<CancellationToken>())).ReturnsAsync(1);
        AssertBlocked(await ExecuteAsync(), "子代理");
    }

    [TestMethod]
    public async Task DifferentRunOfSameAgentStillBlocks()
    {
        SetProjection(Snapshot("caller") with { ActiveExecutionId = "another-run" });
        AssertBlocked(await ExecuteAsync(), "其他智能体");
    }

    [TestMethod]
    public async Task CallerActiveGoalBlocksWithoutTaskBinding()
    {
        _goals.Setup(g => g.GetActiveAsync(Workspace, "session", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Goal(GoalPhase.Active));
        AssertBlocked(await ExecuteAsync(), "Goal");
    }

    [TestMethod]
    public async Task StandaloneGoalBlocksEvenWhenPeerHasNoTaskBinding()
    {
        SetProjection(Snapshot() with
        {
            MainConversationId = "peer-main", State = AgentAvailabilityState.Idle,
            ActivityReason = AgentActivityReason.None, ActiveTurnId = null, ActiveExecutionId = null,
        });
        _goals.Setup(g => g.GetActiveAsync(Workspace, "peer-main", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Goal(GoalPhase.Active) with { AgentInstanceId = "peer", ConversationId = "peer-main" });
        AssertBlocked(await ExecuteAsync(), "Goal");
    }

    [TestMethod]
    [DataRow(GoalPhase.Active)]
    [DataRow(GoalPhase.Paused)]
    [DataRow(GoalPhase.Blocked)]
    [DataRow(GoalPhase.Completed)]
    public async Task ResolveProjectedGoalPhaseEvenAfterExpiry(GoalPhase phase)
    {
        SetProjection(Snapshot() with { ActiveGoalRunId = "goal", ValidUntilUtc = DateTimeOffset.MinValue });
        _goals.Setup(g => g.GetAsync("goal", It.IsAny<CancellationToken>())).ReturnsAsync(Goal(phase));
        var result = await ExecuteAsync();
        if (phase == GoalPhase.Active) AssertBlocked(result, "Goal");
        else Assert.AreEqual("accepted", result.GetProperty("status").GetString());
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ExpiredChildIsCheckedAgainstLiveRunIndex(bool running)
    {
        SetProjection(Snapshot() with { ActiveSubAgentRunId = "child", ValidUntilUtc = DateTimeOffset.MinValue });
        _children.Setup(s => s.FindRunningRunIdAsync("child", It.IsAny<CancellationToken>()))
            .ReturnsAsync(running ? "child-run" : null);
        var result = await ExecuteAsync();
        if (running) AssertBlocked(result, "子代理");
        else Assert.AreEqual("accepted", result.GetProperty("status").GetString());
    }

    [TestMethod]
    [DataRow(AgentActivityReason.TaskExecution)]
    [DataRow(AgentActivityReason.QueuedMessage)]
    [DataRow(AgentActivityReason.Cooling)]
    public async Task OwnershipUnreadMessagesAndCooldownDoNotBlock(AgentActivityReason reason)
    {
        SetProjection(Snapshot() with { ActivityReason = reason, ActiveExecutionId = null, ActiveTurnId = null });
        var result = await ExecuteAsync(guardian: false);
        Assert.AreEqual("accepted", result.GetProperty("status").GetString());
        Assert.AreEqual(JsonValueKind.Null, result.GetProperty("request_id").ValueKind);
        Assert.AreEqual("/desktop/bootstrap/start", _requests.Single().Path);
    }

    [TestMethod]
    public async Task LookupFailureDefersWithoutLeakingException()
    {
        _availability.Setup(a => a.GetAsync(Workspace, "peer", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("internal detail"));
        var result = await ExecuteAsync();
        AssertBlocked(result, "无法确认");
        Assert.DoesNotContain("internal detail", result.GetProperty("error").GetString()!);
    }

    [TestMethod]
    public async Task ForceDoesNotBypassArgumentValidation()
    {
        var result = await ExecuteAsync("""{"force":true,"deploymentMode":"prebuilt-artifact"}""");
        Assert.AreEqual("failed", result.GetProperty("status").GetString());
        StringAssert.Contains(result.GetProperty("error").GetString()!, "artifactDirectory");
        Assert.IsEmpty(_requests);
    }

    [TestMethod]
    public async Task ForceAllowsBusyCliWithoutChangingGuardianBody()
    {
        SetFleet("busy");
        var result = await ExecuteAsync(JsonSerializer.Serialize(new
        {
            requestId = RequestId, force = true, changed_paths = new[] { "Docs/a.md", "Source/PuddingRuntime/A.cs" },
        }));
        Assert.AreEqual("accepted", result.GetProperty("status").GetString());
        Assert.AreEqual("L2", result.GetProperty("releaseTier").GetString());
        AssertDefaultGuardianRequest();
    }

    [TestMethod]
    public async Task IdlePreservesOriginalResponseAndRequest()
    {
        SetProjection(Snapshot() with { State = AgentAvailabilityState.Idle, ActivityReason = AgentActivityReason.None,
            ActiveTurnId = null, ActiveExecutionId = null });
        var result = await ExecuteAsync(JsonSerializer.Serialize(new { requestId = RequestId }));
        Assert.AreEqual("accepted", result.GetProperty("status").GetString());
        Assert.AreEqual(202, result.GetProperty("http_status").GetInt32());
        Assert.AreEqual(RequestId, result.GetProperty("request_id").GetString());
        Assert.AreEqual("stub", result.GetProperty("desktop_response").GetString());
        Assert.AreEqual("build-restart", result.GetProperty("action").GetString());
        Assert.AreEqual("core", result.GetProperty("target").GetString());
        Assert.IsFalse(result.TryGetProperty("releaseTier", out _));
        AssertDefaultGuardianRequest();
        _availability.Verify(a => a.GetAsync(Workspace, "peer", It.IsAny<CancellationToken>()), Times.Once);
        _availability.Verify(a => a.RebuildAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private void AssertDefaultGuardianRequest()
    {
        var (path, body) = _requests.Single();
        Assert.AreEqual("/guardian/commands", path);
        Assert.AreEqual(JsonSerializer.Serialize(new
        {
            requestId = RequestId, action = "build-restart", target = "core", requestedBy = "agent:caller",
            yolo = false, deploymentMode = "desktop-build", artifactDirectory = (string?)null,
            artifactAssemblySha256 = (string?)null, frontendMode = "skip", frontendArtifactDirectory = (string?)null,
            frontendArtifactIndexSha256 = (string?)null,
        }), body);
    }

    [TestMethod]
    [DataRow("build", "Docs/a.md", "L0")]
    [DataRow("start", "Source/PuddingPlatformAdmin/src/main.ts", "L1")]
    public async Task NonInterruptingActionsDoNotCheckOrChangeAction(string action, string path, string tier)
    {
        SetFleet("busy");
        var result = await ExecuteAsync(JsonSerializer.Serialize(new { action, changedPaths = new[] { path } }));
        Assert.AreEqual("accepted", result.GetProperty("status").GetString());
        Assert.AreEqual(tier, result.GetProperty("releaseTier").GetString());
        Assert.AreEqual(action, result.GetProperty("action").GetString());
        _fleet.VerifyNoOtherCalls();
    }
}
