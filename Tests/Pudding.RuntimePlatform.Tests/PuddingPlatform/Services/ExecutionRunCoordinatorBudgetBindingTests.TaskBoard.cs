using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using PuddingAgentRuntimeBridge;
using PuddingCode.Abstractions;
using PuddingCode.Agents;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCode.Tasks;
using PuddingCode.Tools;
using PuddingPlatform.Data;
using PuddingPlatform.Services;
using PuddingPlatform.Services.AgentChat;
using PuddingPlatform.Services.Conversation;
using PuddingPlatform.Services.Execution;
using PuddingRuntime.Services;
using PuddingRuntime.Services.TaskTools;
using PuddingRuntimeTests.Services;
using PuddingRuntimeTests.Tools;

namespace PuddingPlatformTests.Services;

public sealed partial class ExecutionRunCoordinatorBudgetBindingTests
{
    [TestMethod]
    [DataRow("feishu")]
    [DataRow("dingtalk")]
    public async Task TaskBoard_GatewayWithoutProof_CannotReusePeerFacts(string channel)
    {
        var reply = await BoardTurnAsync("reply");
        var run = await ExecuteBoardTurnAsync(reply with
        {
            IsTrustedGatewayIngress = true,
            Metadata = new Dictionary<string, string>(reply.Metadata!)
            {
                [MessageGatewayMetadata.IsGatewayIngress] = "true",
                [MessageGatewayMetadata.ChannelType] = channel
            }
        }, reply.ConversationId);
        Assert.AreEqual(0, run.ExecutorCalls);
        Assert.Contains("Channel account binding", run.Outcome.Terminal.ErrorMessage!);
    }

    [TestMethod]
    [DataRow("reply", true)]
    [DataRow("message", true)]
    [DataRow("heartbeat", true)]
    [DataRow("writer", true)]
    [DataRow("reader", false)]
    [DataRow("external_agent", false)]
    [DataRow("connector", false)]
    [DataRow("other_system", false)]
    [DataRow("wrong_principal", false)]
    [DataRow("reader_delegation", false)]
    [DataRow("missing_delivery", false)]
    [DataRow("unverified_web", false)]
    [DataRow("other_session", false)]
    [DataRow("untrusted", false)]
    [DataRow("subagent_result", false)]
    public async Task TaskBoard_AcceptedTurn_RechecksResidentWithoutImpersonatingUser(string scenario, bool allowed)
    {
        var submit = await BoardTurnAsync(scenario);
        var run = await ExecuteBoardTurnAsync(submit, scenario == "other_session" ? "other" : submit.ConversationId);
        Assert.AreEqual(TurnTerminalKind.Completed, run.Outcome.Terminal.Kind, run.Outcome.Terminal.ErrorMessage);
        var turn = run.Context!;
        Assert.IsNotNull(turn.AgentInstanceId);
        var identity = turn.ExecutionIdentity!;
        Assert.AreEqual(submit.UserId, turn.UserId);
        Assert.IsNull(identity.VerifiedWebUserId);
        Assert.IsNull(identity.PeerTurn);
        var origin = scenario switch
        {
            "writer" or "reader" or "untrusted" => typeof(BridgeOrigin.UserChat),
            "heartbeat" or "other_system" or "connector" => typeof(BridgeOrigin.EventTrigger),
            _ => typeof(BridgeOrigin.AgentDelegation)
        };
        Assert.AreEqual(origin, turn.InvocationOrigin!.GetType());

        var grants = new TestTaskGrant();
        var board = new Mock<IWorkspaceTaskAdminService>(MockBehavior.Strict);
        board.Setup(b => b.ListTasksAsync(It.IsAny<TaskAdminListQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TaskAdminListResult { Total = 0, Items = [] });
        var tool = new ManageTasksTool(board.Object, Options.Create(new WorkspaceTaskFeatureOptions { Enabled = true }),
            NullLogger<ManageTasksTool>.Instance, grants);
        var guard = Mock.Of<IAgentWorkspaceGuard>(g => g.CanExecuteTool(turn.AgentInstanceId, "manage_tasks") == WorkspaceGuardDecision.Allow());
        var execution = new Mock<IPuddingToolExecutionService>();
        ToolPermissionEvidence? evidence = null;
        execution.Setup(e => e.ExecuteAsync("manage_tasks", It.IsAny<string>(), It.IsAny<ToolExecutionContext>(),
            null, It.IsAny<CancellationToken>())).Returns((string _, string args, ToolExecutionContext context,
            CapabilityPolicy? _, CancellationToken ct) =>
        {
            evidence = context.PermissionEvidence;
            return tool.ExecuteAsync(new ToolExecutionRequest { ToolCallId = "call", ArgumentsJson = args, Context = context }, ct);
        });
        var invoker = new ToolInvocationService(execution.Object, guard);
        var call = new ToolInvocationRequest
        {
            ToolName = "manage_tasks", ToolCallId = "call", ArgumentsJson = """{"action":"list"}""",
            WorkspaceId = turn.WorkspaceId, SessionId = turn.ConversationId, AgentInstanceId = turn.AgentInstanceId,
            ExecutionIdentity = identity, ActiveTask = turn.ActiveTask
        };
        var result = await invoker.InvokeAsync(call);
        Assert.IsNotNull(evidence);
        Assert.AreEqual("allowed", evidence.Decision);
        Assert.AreEqual(allowed, result.Success,
            $"origin={origin.Name}, sender={submit.Metadata?.GetValueOrDefault(MessageFabricTurnMetadata.FromKind)}, " +
            $"boardUser={identity.TaskBoardUserId}, restricted={identity.TaskBoardRestricted}, evidence={evidence.Decision}, {result.Error}");
        if (allowed)
        {
            Assert.IsFalse(identity.TaskBoardRestricted);
            Assert.AreEqual(scenario == "writer" ? "writer" : null, identity.TaskBoardUserId);
            grants.Caller = grants.Caller! with { IsFrozen = true };
            result = await invoker.InvokeAsync(call);
        }
        Assert.IsFalse(result.Success);
        using var error = JsonDocument.Parse(result.Error!);
        Assert.AreEqual("Forbidden", error.RootElement.GetProperty("error").GetProperty("code").GetString());
        board.Verify(b => b.ListTasksAsync(It.IsAny<TaskAdminListQuery>(), It.IsAny<CancellationToken>()),
            allowed ? Times.Once() : Times.Never());
    }

    private static async Task<SubmitTurnCommand> BoardTurnAsync(string scenario)
    {
        if (scenario is "writer" or "reader")
            return new("conv-1", "ws-1", scenario, "request", "input",
                new RecipientRequest { Type = "agent", AgentIds = ["agent-1"] },
                [new ContentPart { Type = "text", Text = "hello" }], null);

        var from = scenario switch
        {
            "heartbeat" or "other_system" => new MessageAddress { Kind = "system", Id = scenario },
            "external_agent" or "connector" => new MessageAddress { Kind = scenario, Id = "peer" },
            _ => new MessageAddress { Kind = "agent", Id = "peer" }
        };
        var metadata = new Dictionary<string, string>();
        if (scenario is "other_system" or "connector" or "external_agent")
            metadata[MessageDeliveryPolicy.CanonicalTurnMetadataKey] = "true";
        if (scenario == "message")
        {
            metadata["source"] = "agent_tool";
            metadata["intent"] = MessageIntents.Delegate;
        }
        else if (from.Kind == "system") metadata["source"] = "heartbeat";
        else
        {
            metadata["source"] = "conversation_reply_projection";
            metadata["intent"] = MessageIntents.AgentReply;
            metadata["reply_to_message_id"] = "original";
            metadata[MessageDeliveryPolicy.ReplyFollowUpMetadataKey] = "true";
        }
        var command = await MessageDeliveryDispatcherTests.DispatchToMainAsync(from, metadata);
        Assert.AreEqual(MessagePrincipalIdentity.FromSender(from.Kind, from.Id), command.UserId);
        var facts = new Dictionary<string, string>(command.Metadata!);
        if (scenario == "missing_delivery") facts.Remove(MessageFabricTurnMetadata.DeliveryId);
        if (scenario == "unverified_web") facts[ChannelDevelopmentTrust.WebIngress] = "true";
        return scenario switch
        {
            "wrong_principal" => command with { UserId = MessagePrincipalIdentity.FromSender("agent", "other") },
            "reader_delegation" => command with { UserId = "reader" },
            "untrusted" => command with { IsTrustedMessageFabricIngress = false },
            "subagent_result" => command with { Metadata = new Dictionary<string, string>(command.Metadata!)
                { ["source"] = "subagent", ["intent"] = MessageIntents.SubAgentResult } },
            _ => command with { Metadata = facts }
        };
    }

    [TestMethod]
    public async Task AssignmentWithTextModelKeepsImageNoticeAndNeverSendsFrames()
    {
        const string task = "task";
        const string assignment = "assignment";
        const string image = "vision-0123456789abcdef0123456789abcdef";
        var submit = await BoardTurnAsync("writer");
        var images = new Mock<ITaskImages>(MockBehavior.Strict);
        images.Setup(i => i.ReadAsync("ws-1", task, null, It.IsAny<CancellationToken>(), true, null, false, null))
            .ReturnsAsync(new TaskImageBatch([], [new(image, null, "image/png", 123)], $"含 1 张图，不支持读图。artifactId：{image}"));
        var result = await ExecuteBoardTurnAsync(submit with
        {
            IsTrustedMessageFabricIngress = true,
            Metadata = new Dictionary<string, string>
            {
                [MessageFabricTurnMetadata.IsIngress] = "true",
                [MessageFabricTurnMetadata.FromKind] = "system",
                [MessageFabricTurnMetadata.FromId] = TaskInstructionEnvelope.FromSystemId,
                [MessageFabricTurnMetadata.MessageId] = TaskDispatchIds.BuildMessageId(TaskDispatchIds.BuildIdempotencyKey(task, assignment)),
                [MessageFabricTurnMetadata.CliAssignmentId] = assignment,
                ["task_id"] = task, ["assignment_id"] = assignment
            }
        }, submit.ConversationId, images.Object);
        Assert.IsNotNull(result.Context);
        StringAssert.Contains(result.Context.MessageText, image);
        StringAssert.Contains(result.Context.MessageText, "含 1 张图");
        Assert.IsNull(result.Context.VisualArtifactIds);
        Assert.IsNull(result.Context.ContentParts);
    }

    private static async Task<RunResult> ExecuteBoardTurnAsync(SubmitTurnCommand submit, string mainSession,
        ITaskImages? taskImages = null)
    {
        await using var host = await CoordinatorHost.CreateAsync(false);
        using var scope = host.Provider.CreateScope();
        var services = scope.ServiceProvider;
        var acceptance = new SubmitTurnHandler(new ConversationAcceptanceStore(services.GetRequiredService<PlatformDbContext>(),
            new CommittedEventSignal(), NullLogger<ConversationAcceptanceStore>.Instance),
            Mock.Of<IVisualArtifactLocalFileResolver>(), NullLogger<SubmitTurnHandler>.Instance);
        await acceptance.HandleAsync(submit, default);
        var leases = new SqliteExecutionLeaseStore(services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<SqliteExecutionLeaseStore>.Instance);
        var lease = await leases.TryAcquireAsync("worker", TimeSpan.FromMinutes(1), default);
        Assert.IsNotNull(lease);
        var executor = new CapturingExecutor();
        var profiles = new Mock<IAgentRuntimeProfileResolver>();
        var agent = submit.Recipients.AgentIds!.Single();
        var profile = await new FakeProfileResolver().ResolveAsync(submit.WorkspaceId, agent);
        profiles.Setup(p => p.ResolveAsync(submit.WorkspaceId, agent, It.IsAny<CancellationToken>()))
            .ReturnsAsync(profile with { MainSessionId = mainSession });
        var coordinator = new ExecutionRunCoordinator(leases, new FakeJournal(), executor, profiles.Object,
            new FakeSnapshotFactory(), new ChatMessageRepository(services.GetRequiredService<IDbContextFactory<PlatformDbContext>>()),
            services.GetRequiredService<IExecutionCommandReader>(), new FakeInbox(), new FakeAudioResolver(),
            new FakeLlmConfigService(), NullLogger<ExecutionRunCoordinator>.Instance, taskImages: taskImages);
        var outcome = await coordinator.ExecuteAsync(lease, default);
        return new RunResult(outcome, executor.Calls, executor.LastContext);
    }
}
