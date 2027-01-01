using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using PuddingAgentHub.Contracts;
using PuddingChatScope;
using PuddingRuntime.Services.AgentTools;
using PuddingRuntime.Services.Messaging;
using PuddingAgentRuntimeBridge;
using PuddingCliRuntime;
using PuddingCode.Configuration;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCode.Services;
using PuddingCode.Tasks;
using PuddingHost.Services;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Tasks;
using Microsoft.AspNetCore.Mvc;
using PuddingWorkspaceIsolation;
using PuddingWorkspaceIsolation.Contracts;

namespace PuddingWebApiTests;

[TestClass, DoNotParallelize]
[TestCategory("Component.PuddingWebApi")]
public sealed class StudioPeerHubTests
{
    [TestMethod]
    public Task ProjectBasePath_DelegationUsesProjectWithTemporaryScope() =>
        VerifyDelegationAsync(fanOut: false, useProject: true);

    [TestMethod]
    public async Task ProjectBasePath_MainCliChangesDirectoryAndStartsNewThread()
    {
        var isolation = new Mock<IWorkspaceIsolationManager>();
        var manager = new WorkspaceIsolationManager();
        isolation.Setup(i => i.AcquireAsync(It.IsAny<WorkspaceIsolationAcquireRequest>(), It.IsAny<CancellationToken>()))
            .Returns((WorkspaceIsolationAcquireRequest request, CancellationToken ct) => manager.AcquireAsync(request, ct));
        using var factory = new CustomWebApplicationFactory(s => s.AddSingleton(isolation.Object));
        factory.RegisterWorkspaceTestAdmin();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var paths = services.GetRequiredService<PuddingDataPaths>();
        var cache = services.GetRequiredService<IWorkspaceProjectRootCache>();
        var main = await CreateAgentAsync(services, "agy");
        File.WriteAllText(paths.SystemConfigFile("studio-cli.json"), JsonSerializer.Serialize(new[] {
            new StudioCliInstallation("default", "agy", "admin", "antigravity", Executable: StudioCliCatalog.ResolveNodeExecutable())
        }, JsonSerializerOptions.Web));
        var provider = services.GetRequiredService<StudioCliCatalog>().Resolve("default", "agy", "admin");
        var bridges = services.GetRequiredService<IAgentRuntimeBridgeFactory<TurnExecutionContext>>();
        foreach (var (name, reason) in new[] { ("first project", "first"), ("second project", "directory_changed") })
        {
            var project = Directory.CreateDirectory(Path.Combine(paths.DataRoot, name)).FullName;
            cache.Set("default", project);
            File.WriteAllText(Path.Combine(project, "acp"), AcpFixture);
            using var turnScope = factory.Services.CreateScope();
            var turnServices = turnScope.ServiceProvider;
            var journal = turnServices.GetRequiredService<IExecutionJournal>();
            await turnServices.GetRequiredService<ISubmitTurnHandler>().HandleAsync(new SubmitTurnCommand(main, "default",
                "admin", "request-" + reason, "message-" + reason, new RecipientRequest { Type = "agent", AgentIds = ["agy"] },
                [new ContentPart { Type = "text", Text = "check cwd" }], null), default);
            var lease = (await turnServices.GetRequiredService<IExecutionLeaseStore>().TryAcquireAsync("test", TimeSpan.FromMinutes(1), default))!;
            await journal.StartRunAsync(lease, "snapshot", new("start-" + reason, "turn.started", 1, "default", lease.TurnId,
                lease.CommandId, lease.RunId, null, null, null, null, JsonSerializer.SerializeToElement(new { })), default);
            var bridge = bridges.Bind(new TurnExecutionContext(main, "default", lease.TurnId, lease.CommandId, lease.RunId,
                "agy", null, "check cwd", "admin", null, null, null, new() { ProviderId = "test", ProfileId = "test", ModelId = "test" },
                null, null, 20, null, null, null, new(default), null, null)
            {
                TraceId = null, HubLease = lease, ExecutionProvider = provider, IsCliMainSession = true
            });
            var events = new List<BridgeEvent>();
            await foreach (var evt in bridge.ExecuteAsync(new(bridge.Turn, "check cwd"), default)) events.Add(evt);
            var terminal = events.Last();
            Assert.AreEqual(BridgeEventTypes.TurnCompleted, terminal.Type, terminal.Payload.ToString());
            var reply = terminal.Payload.GetProperty("reply").GetString()!;
            Assert.AreEqual(project, reply);
            Assert.AreEqual(reason, events.Single(e => e.Type == BridgeEventTypes.UsageReported)
                .Payload.GetProperty("threadReason").GetString());
            isolation.Verify(i => i.AcquireAsync(It.Is<WorkspaceIsolationAcquireRequest>(r =>
                r.WorkspaceRoot == project && r.PipelineStorageRoot == Path.Combine(paths.RuntimeRoot, "cli-work")),
                It.IsAny<CancellationToken>()), Times.Once);
            await journal.CommitTerminalAsync(lease, TurnTerminal.Success(reply, null), [], default);
        }
    }

    [TestMethod]
    public async Task AskUserQuestion_ApiCatalogAndIdleHttpAnswerUseBuiltInUserTurn()
    {
        using var factory = new CustomWebApplicationFactory(s =>
        {
            foreach (var worker in s.Where(d => d.ServiceType == typeof(IHostedService) &&
                d.ImplementationType?.Name is "ChatExecutionWorker" or "ConversationReplyProjectionWorker").ToArray())
                s.Remove(worker);
        });
        factory.RegisterWorkspaceTestAdmin();
        using var scope = factory.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var main = await CreateAgentAsync(sp, "api-agent");
        var catalog = sp.GetRequiredService<PuddingCode.Tools.IPuddingToolCatalogService>();
        Assert.IsTrue(catalog.ListTools("default", enabledByDefaultOnly: true).Any(t => t.ToolId == "ask_user_question"));
        var tool = sp.GetRequiredService<PuddingRuntime.Services.Tools.AskUserQuestionTool>();
        var sent = await tool.ExecuteAsync(new()
        {
            ToolCallId = "call",
            ArgumentsJson = """{"title":"意见","description":"请补充","questions":[{"kind":"free_text","id":"note","prompt":"意见"}]}""",
            Context = new()
            {
                WorkspaceId = "default", SessionId = main, AgentInstanceId = "api-agent",
                ExecutionIdentity = new() { Kind = RuntimeExecutionKind.ConversationTurn, ConversationId = main,
                    RunId = "run", TraceId = null, TaskBoardUserId = "admin" }
            }
        });
        Assert.IsTrue(sent.Success, sent.Error);
        var id = JsonSerializer.Deserialize<JsonElement>(sent.Output).GetProperty("questionId").GetString();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", JwtHelper.GenerateToken("admin", "admin"));
        var post = await client.PostAsJsonAsync($"/api/me/questions/{id}/answer",
            new { idempotencyKey = "mobile-key", answers = new[] { new { questionId = "note", freeText = "稍后再发" } } });
        Assert.AreEqual(HttpStatusCode.OK, post.StatusCode, await post.Content.ReadAsStringAsync());
        var receipt = await post.Content.ReadFromJsonAsync<QuestionAnswerReceipt>();
        Assert.AreEqual("woken", receipt!.DeliveryState);
        Assert.AreEqual(main, receipt.TargetSessionId);
        var command = await sp.GetRequiredService<PlatformDbContext>().ChatExecutionCommands
            .SingleAsync(c => c.UserMessageId == receipt.DeliveredMessageId);
        Assert.IsNull(command.ExecutionProviderJson);
        Assert.AreEqual("api-agent", command.AgentInstanceId);
        Assert.AreEqual("admin", command.UserId);
    }

    [TestMethod]
    public async Task AskUserQuestion_FromCliPipeThroughAuthenticatedHttp_QueuesOnceOnOriginalSession()
    {
        using var factory = new CustomWebApplicationFactory(s =>
        {
            foreach (var service in s.Where(d => d.ServiceType == typeof(IHostedService) &&
                d.ImplementationType?.Name is "ChatExecutionWorker" or "ConversationReplyProjectionWorker").ToArray())
                s.Remove(service);
        });
        factory.RegisterWorkspaceTestAdmin();
        using var scope = factory.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var paths = sp.GetRequiredService<PuddingDataPaths>();
        var main = await CreateAgentAsync(sp, "agy");
        File.WriteAllText(paths.SystemConfigFile("studio-cli.json"), JsonSerializer.Serialize(new[] {
            new StudioCliInstallation("default", "agy", "admin", "antigravity", Executable: StudioCliCatalog.ResolveNodeExecutable())
        }, JsonSerializerOptions.Web));
        var project = Directory.CreateDirectory(Path.Combine(paths.DataRoot, "ask project")).FullName;
        sp.GetRequiredService<IWorkspaceProjectRootCache>().Set("default", project);
        File.WriteAllText(Path.Combine(project, "acp"), AcpFixture);
        const string prompt = "check user question";
        await sp.GetRequiredService<ISubmitTurnHandler>().HandleAsync(new SubmitTurnCommand(main, "default",
            "admin", "request", "message", new RecipientRequest { Type = "agent", AgentIds = ["agy"] },
            [new ContentPart { Type = "text", Text = prompt }], null), default);
        var queue = sp.GetRequiredService<IExecutionLeaseStore>();
        var lease = (await queue.TryAcquireAsync("test", TimeSpan.FromMinutes(1), default))!;
        var journal = sp.GetRequiredService<IExecutionJournal>();
        await journal.StartRunAsync(lease, "snapshot", new("start", "turn.started", 1, "default", lease.TurnId,
            lease.CommandId, lease.RunId, null, null, null, null, JsonSerializer.SerializeToElement(new { })), default);
        var bridge = sp.GetRequiredService<IAgentRuntimeBridgeFactory<TurnExecutionContext>>().Bind(
            new TurnExecutionContext(main, "default", lease.TurnId, lease.CommandId, lease.RunId,
                "agy", null, prompt, "admin", null, null, null, new() { ProviderId = "test", ProfileId = "test", ModelId = "test" },
                null, null, 20, null, null, null, new(default), null, null)
            {
                TraceId = null, HubLease = lease, IsCliMainSession = true,
                ExecutionProvider = sp.GetRequiredService<StudioCliCatalog>().Resolve("default", "agy", "admin")
            });
        var terminal = (await bridge.ExecuteAsync(new(bridge.Turn, prompt), default).ToListAsync()).Last();
        Assert.AreEqual(BridgeEventTypes.TurnCompleted, terminal.Type, terminal.Payload.ToString());
        var reply = terminal.Payload.GetProperty("reply").GetString()!;
        var dispatched = JsonSerializer.Deserialize<JsonElement>(reply);
        Assert.AreEqual("pending", dispatched.GetProperty("status").GetString(), reply);
        var id = dispatched.GetProperty("questionId").GetString();
        using var client = factory.CreateClient();
        const string url = "/api/me/questions";
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync(url)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", JwtHelper.GenerateToken("admin", "admin"));
        var cards = await client.GetFromJsonAsync<AgentQuestionDto[]>(url + "?workspaceId=default&status=pending");
        Assert.AreEqual(id, cards!.Single().QuestionId);
        var card = await client.GetFromJsonAsync<AgentQuestionDto>($"{url}/{id}");
        Assert.AreEqual("cli", card!.AgentSourceKind);
        Assert.AreEqual(main, card.SessionId);
        Assert.AreEqual("agy", card.AgentId);
        Assert.IsTrue(card.Questions.Single().AllowOther);
        var body = new { idempotencyKey = "key", answers = new[] { new { questionId = "time", otherText = "tomorrow" } } };
        var answerUrl = $"{url}/{id}/answer";
        var post = await client.PostAsJsonAsync(answerUrl, body);
        Assert.AreEqual(HttpStatusCode.OK, post.StatusCode, await post.Content.ReadAsStringAsync());
        var receipt = await post.Content.ReadFromJsonAsync<QuestionAnswerReceipt>();
        Assert.AreEqual("queued", receipt!.DeliveryState);
        var replay = await client.PostAsJsonAsync(answerUrl, body);
        Assert.AreEqual(receipt, await replay.Content.ReadFromJsonAsync<QuestionAnswerReceipt>());
        var conflict = await client.PostAsJsonAsync(answerUrl, body with { idempotencyKey = "second" });
        Assert.AreEqual(HttpStatusCode.Conflict, conflict.StatusCode);
        var json = await conflict.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual("already_resolved", json.GetProperty("code").GetString());
        Assert.AreEqual("already_resolved", json.GetProperty("errorCode").GetString());
        Assert.IsNull(await queue.TryAcquireAsync("second", TimeSpan.FromMinutes(1), default));
        await journal.CommitTerminalAsync(lease, TurnTerminal.Success(reply, null), [], default);
        var next = await queue.TryAcquireAsync("second", TimeSpan.FromMinutes(1), default);
        Assert.AreEqual(main, next!.ConversationId);
        var command = await sp.GetRequiredService<PlatformDbContext>().ChatExecutionCommands.SingleAsync(c => c.CommandId == next.CommandId);
        Assert.AreEqual(receipt.DeliveredMessageId, command.UserMessageId);
        Assert.AreEqual("agy", command.AgentInstanceId);
        StringAssert.Contains(command.ExecutionProviderJson, "cli:antigravity");
    }

    [TestMethod]
    public async Task MainUserChatResumesWithOnlyPublicDeltaAndSkipsPeerTurns()
    {
        using var factory = new CustomWebApplicationFactory(s =>
        {
            foreach (var service in s.Where(d => d.ServiceType == typeof(IHostedService) &&
                d.ImplementationType?.Name is "ChatExecutionWorker" or "ConversationReplyProjectionWorker").ToArray())
                s.Remove(service);
        });
        factory.RegisterWorkspaceTestAdmin();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var paths = services.GetRequiredService<PuddingDataPaths>();
        var main = await CreateAgentAsync(services, "agy");
        File.WriteAllText(paths.SystemConfigFile("studio-cli.json"), JsonSerializer.Serialize(new[] {
            new StudioCliInstallation("default", "agy", "admin", "antigravity", Executable: StudioCliCatalog.ResolveNodeExecutable())
        }, JsonSerializerOptions.Web));
        var project = Directory.CreateDirectory(Path.Combine(paths.DataRoot, "main project")).FullName;
        services.GetRequiredService<IWorkspaceProjectRootCache>().Set("default", project);
        File.WriteAllText(Path.Combine(project, "acp"), AcpFixture);

        async Task<string> Turn(string id, string? answer = null, bool peer = false, bool delta = false)
        {
            using var turnScope = factory.Services.CreateScope();
            var sp = turnScope.ServiceProvider;
            var facts = peer ? new Dictionary<string, string>
            {
                [MessageFabricTurnMetadata.IsIngress] = "true", [MessageFabricTurnMetadata.FromKind] = "agent",
                [MessageFabricTurnMetadata.FromId] = "another", [MessageFabricTurnMetadata.MessageId] = id,
                [MessageFabricTurnMetadata.CausationId] = "parent-" + id
            } : null;
            var text = "inspect main prompt " + id;
            await sp.GetRequiredService<ISubmitTurnHandler>().HandleAsync(new SubmitTurnCommand(main, "default",
                "admin", "request-" + id, id, new RecipientRequest { Type = "agent", AgentIds = ["agy"] },
                [new ContentPart { Type = "text", Text = text }], facts) { IsTrustedMessageFabricIngress = peer }, default);
            var lease = (await sp.GetRequiredService<IExecutionLeaseStore>().TryAcquireAsync("test", TimeSpan.FromMinutes(1), default))!;
            var journal = sp.GetRequiredService<IExecutionJournal>();
            await journal.StartRunAsync(lease, "snapshot", new("started-" + id, "turn.started", 1, "default", lease.TurnId,
                lease.CommandId, lease.RunId, null, null, null, null, JsonSerializer.SerializeToElement(new { })), default);
            if (answer == null)
            {
                var bridge = sp.GetRequiredService<IAgentRuntimeBridgeFactory<TurnExecutionContext>>().Bind(
                    new TurnExecutionContext(main, "default", lease.TurnId, lease.CommandId, lease.RunId,
                        "agy", null, text, "admin", null, null, null, new() { ProviderId = "test", ProfileId = "test", ModelId = "test" },
                        null, null, 20, null, null, null, new(default), null, null)
                    {
                        TraceId = null, HubLease = lease, IsCliMainSession = true,
                        ExecutionProvider = sp.GetRequiredService<StudioCliCatalog>().Resolve("default", "agy", "admin")
                    });
                var events = await bridge.ExecuteAsync(new(bridge.Turn, text), default).ToListAsync();
                var terminal = events.Last();
                Assert.AreEqual(BridgeEventTypes.TurnCompleted, terminal.Type, terminal.Payload.ToString());
                var usage = events.Single(e => e.Type == BridgeEventTypes.UsageReported).Payload;
                Assert.AreEqual(id == "first" ? "first" : "resume", usage.GetProperty("threadReason").GetString());
                if (id != "first")
                    Assert.AreEqual(delta, usage.GetProperty("threadChanges").GetProperty("historyAdvanced").GetBoolean());
                answer = terminal.Payload.GetProperty("reply").GetString()!;
            }
            await journal.CommitTerminalAsync(lease, TurnTerminal.Success(answer, null), [], default);
            return answer;
        }

        await Turn("first");
        await Turn("public-api", "public-answer");
        await Turn("peer", "peer-secret", peer: true);
        var prompt = await Turn("back", delta: true);
        StringAssert.Contains(prompt, "user inspect main prompt public-api");
        StringAssert.Contains(prompt, "assistant public-answer");
        Assert.DoesNotContain("prompt first", prompt);
        Assert.DoesNotContain("prompt peer", prompt);
        Assert.DoesNotContain("peer-secret", prompt);
        Assert.DoesNotContain("公开历史交接", prompt);
        await Turn("peer-again", "peer-secret", peer: true);
        var steady = await Turn("steady");
        Assert.DoesNotContain("public-answer", steady);
        Assert.DoesNotContain("新增公开消息", steady);
        Assert.DoesNotContain("peer-secret", steady);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SecondDelegationSeesOnlyItsPreviousPublicAnswer(bool direct)
    {
        using var factory = new CustomWebApplicationFactory(s =>
        {
            foreach (var service in s.Where(d => d.ServiceType == typeof(IHostedService) &&
                d.ImplementationType?.Name is "ChatExecutionWorker" or "ConversationReplyProjectionWorker").ToArray())
                s.Remove(service);
        });
        factory.RegisterWorkspaceTestAdmin();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var paths = services.GetRequiredService<PuddingDataPaths>();
        var origin = await CreateAgentAsync(services, "requester");
        var main = await CreateAgentAsync(services, "agy");
        File.WriteAllText(paths.SystemConfigFile("studio-cli.json"), JsonSerializer.Serialize(new[] {
            new StudioCliInstallation("default", "agy", "admin", "antigravity", Executable: StudioCliCatalog.ResolveNodeExecutable())
        }, JsonSerializerOptions.Web));
        var project = Directory.CreateDirectory(Path.Combine(paths.DataRoot, "peer project")).FullName;
        services.GetRequiredService<IWorkspaceProjectRootCache>().Set("default", project);
        File.WriteAllText(Path.Combine(project, "acp"), AcpFixture);

        async Task<string> RunAsync(string id, string? answer = null, string sender = "requester", string? conversation = null)
        {
            using var turnScope = factory.Services.CreateScope();
            var sp = turnScope.ServiceProvider;
            var facts = new Dictionary<string, string>
            {
                [MessageFabricTurnMetadata.IsIngress] = "true", [MessageFabricTurnMetadata.FromKind] = "agent",
                [MessageFabricTurnMetadata.FromId] = sender, [MessageFabricTurnMetadata.MessageId] = id,
                [MessageFabricTurnMetadata.CausationId] = "parent-" + id,
                [MessageFabricTurnMetadata.ConversationId] = conversation ?? origin
            };
            if (direct) facts[MessageFabricTurnMetadata.CliDirect] = "true";
            if (id == "relay") facts["message_fabric_cli_ancestors"] = """["other-upstream"]""";
            if (!direct && id == "second")
            {
                facts["source"] = "conversation_reply_projection";
                facts["intent"] = "agent_reply";
                facts["reply_to_message_id"] = "earlier-request";
                facts[MessageDeliveryPolicy.ReplyFollowUpMetadataKey] = "true";
                facts[MessageFabricTurnMetadata.ReplyExpected] = "false";
            }
            var text = "inspect peer prompt " + id;
            await sp.GetRequiredService<ISubmitTurnHandler>().HandleAsync(new SubmitTurnCommand(main, "default",
                "admin", "request-" + id, id, new RecipientRequest { Type = "agent", AgentIds = ["agy"] },
                [new ContentPart { Type = "text", Text = text }], id == "private" ? null : facts)
                { IsTrustedMessageFabricIngress = id != "private" }, default);
            var lease = (await sp.GetRequiredService<IExecutionLeaseStore>().TryAcquireAsync("test", TimeSpan.FromMinutes(1), default))!;
            var journal = sp.GetRequiredService<IExecutionJournal>();
            await journal.StartRunAsync(lease, "snapshot", new("started-" + id, "turn.started", 1, "default", lease.TurnId,
                lease.CommandId, lease.RunId, null, null, null, null, JsonSerializer.SerializeToElement(new { })), default);
            var output = answer;
            if (answer == null)
            {
                var bridge = sp.GetRequiredService<IAgentRuntimeBridgeFactory<TurnExecutionContext>>().Bind(
                    new TurnExecutionContext(main, "default", lease.TurnId, lease.CommandId, lease.RunId,
                        "agy", null, text, "admin", null, null, null, new() { ProviderId = "test", ProfileId = "test", ModelId = "test" },
                        null, null, 20, null, null, null, new(default), null, null)
                    {
                        TraceId = null, HubLease = lease, ExecutionProvider = sp.GetRequiredService<StudioCliCatalog>().Resolve("default", "agy", "admin"),
                        InvocationOrigin = new BridgeOrigin.AgentDelegation("parent-" + id)
                    });
                var events = await bridge.ExecuteAsync(new(bridge.Turn, text), default).ToListAsync();
                var terminal = events.Last();
                Assert.AreEqual(BridgeEventTypes.TurnCompleted, terminal.Type, terminal.Payload.ToString());
                output = terminal.Payload.GetProperty("reply").GetString()!;
                Assert.AreEqual("temporary", events.Single(e => e.Type == BridgeEventTypes.UsageReported)
                    .Payload.GetProperty("threadReason").GetString());
            }
            await journal.CommitTerminalAsync(lease, TurnTerminal.Success(output, null)
                with { Diagnostic = JsonSerializer.SerializeToElement(new { detail = "private-diagnostic" }) }, [], default);
            return output!;
        }

        var first = await RunAsync("first");
        Assert.AreEqual("已核对卡 a35e14b3，规格见 Docs/spec.md", first);
        await RunAsync("other", "foreign-sender", sender: "elsewhere");
        await RunAsync("different", "foreign-conversation", conversation: "elsewhere");
        if (direct) await RunAsync("relay", "foreign-relay");
        await RunAsync("private", "foreign-main-chat");
        var second = await RunAsync("second");
        StringAssert.Contains(second, first);
        StringAssert.Contains(second, "inspect peer prompt second");
        Assert.DoesNotContain("inspect peer prompt first", second);
        Assert.DoesNotContain("foreign-", second);
        Assert.DoesNotContain("private-diagnostic", second);
        await RunAsync("secret", "Bearer fake-test-value");
        var afterSecret = await RunAsync("after");
        Assert.DoesNotContain("fake-test-value", afterSecret);
        Assert.DoesNotContain("上轮答复", afterSecret);
    }

    [TestMethod]
    public Task SingleRecipientCanReachAnotherResidentWithoutFanOut() => VerifyDelegationAsync(fanOut: false);

    [TestMethod]
    public Task FanOutListsDeliveredSiblingAndDeliversOneScopedRequest() => VerifyDelegationAsync(fanOut: true);

    [TestMethod]
    public Task ExhaustedMessageBudgetRejectsWithRemainingValues() =>
        VerifyDelegationAsync(fanOut: true, configuredBudget: new StudioHubBudgetOptions(MessageBudget: 0, HopBudget: 2));

    [TestMethod]
    public Task IncreasedHubBudgetAllowsMultipleSendsAndDeeperRelaysWithoutBreakingIsolation() =>
        VerifyDelegationAsync(fanOut: true, configuredBudget: new StudioHubBudgetOptions(MessageBudget: 2, HopBudget: 4));

    [TestMethod]
    public void RuntimeConfigurationBindsStudioHubBudgetAndNormalizesBounds()
    {
        using (var factory = new CustomWebApplicationFactory())
        {
            var defaults = factory.Services.GetRequiredService<StudioHubBudgetOptions>();
            Assert.AreEqual(1, defaults.MessageBudget);
            Assert.AreEqual(16, defaults.ManagerMessageBudget);
            Assert.AreEqual(8, new StudioHubBudgetOptions(8, ManagerMessageBudget: 1).Normalized().ManagerMessageBudget);
            Assert.AreEqual(32, new StudioHubBudgetOptions(1, ManagerMessageBudget: 88).Normalized().ManagerMessageBudget);
            Assert.AreEqual(2, defaults.HopBudget);
        }

        const string msgKey = "Pudding__StudioHub__MessageBudget";
        const string hopKey = "Pudding__StudioHub__HopBudget";
        const string managerKey = "Pudding__StudioHub__ManagerMessageBudget";
        var prevManager = Environment.GetEnvironmentVariable(managerKey);
        var prevMsg = Environment.GetEnvironmentVariable(msgKey);
        var prevHop = Environment.GetEnvironmentVariable(hopKey);
        try
        {
            Environment.SetEnvironmentVariable(managerKey, "9");
            Environment.SetEnvironmentVariable(msgKey, "3");
            Environment.SetEnvironmentVariable(hopKey, "5");
            using var configured = new CustomWebApplicationFactory();
            var bound = configured.Services.GetRequiredService<StudioHubBudgetOptions>();
            Assert.AreEqual(3, bound.MessageBudget);
            Assert.AreEqual(9, bound.ManagerMessageBudget);
            Assert.AreEqual(5, bound.HopBudget);
        }
        finally
        {
            Environment.SetEnvironmentVariable(managerKey, prevManager);
            Environment.SetEnvironmentVariable(msgKey, prevMsg);
            Environment.SetEnvironmentVariable(hopKey, prevHop);
        }

        var clampedLow = new StudioHubBudgetOptions(MessageBudget: -5, HopBudget: -1).Normalized();
        Assert.AreEqual(0, clampedLow.MessageBudget);
        Assert.AreEqual(0, clampedLow.HopBudget);

        var clampedHigh = new StudioHubBudgetOptions(MessageBudget: 999, HopBudget: 999).Normalized();
        Assert.AreEqual(StudioHubBudgetOptions.MaxMessageBudget, clampedHigh.MessageBudget);
        Assert.AreEqual(StudioHubBudgetOptions.MaxHopBudget, clampedHigh.HopBudget);
    }

    [TestMethod]
    public async Task HopBudgetExhaustionPipeErrorIncludesRemainingValues()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var turn = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        int allowed = -1;
        await using var pipe = new PuddingHubShim.HubTurnPipe((name, args, ct) =>
            throw new HubException(HubError.HopBudgetExceeded) { RemainingHopBudget = 0, RemainingMessageBudget = 1 },
            pid => pid == Volatile.Read(ref allowed), turn.Token);
        var start = new System.Diagnostics.ProcessStartInfo("node")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8, StandardInputEncoding = new System.Text.UTF8Encoding(false)
        };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Tools", "StudioCliAgents", "pudding-hub.mjs"));
        start.ArgumentList.Add("mcp");
        start.ArgumentList.Add(pipe.Name);
        using var worker = System.Diagnostics.Process.Start(start)!;
        Volatile.Write(ref allowed, worker.Id);
        try
        {
            await worker.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 1, method = "tools/call",
                @params = new { name = "hub_send_message", arguments = new { operationId = "op", to = "codex", text = "hi" } }
            }));
            var response = JsonSerializer.Deserialize<JsonElement>((await worker.StandardOutput.ReadLineAsync(timeout.Token))!)
                .GetProperty("result");
            Assert.IsTrue(response.GetProperty("isError").GetBoolean());
            var text = response.GetProperty("content")[0].GetProperty("text").GetString()!;
            StringAssert.StartsWith(text, "HopBudgetExceeded");
            StringAssert.Contains(text, "remainingHopBudget=0");
            StringAssert.Contains(text, "remainingMessageBudget=1");
        }
        finally { worker.StandardInput.Close(); if (!worker.HasExited) worker.Kill(true); }
    }

    private static async Task<string> CreateAgentAsync(IServiceProvider services, string id, string actor = "admin",
        AgentCapabilitiesConfig? capabilities = null)
    {
        var paths = services.GetRequiredService<PuddingDataPaths>();
        var sessions = services.GetRequiredService<ISessionRepository>();
        var main = await sessions.EnsureMainAsync("default", "agent", id, "global:general-assistant", actor, id);
        void Write(string file, object value)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, JsonSerializer.Serialize(value, JsonSerializerOptions.Web));
        }
        Write(paths.WorkspaceAgentRefFile("default", id), new WorkspaceAgentRef { WorkspaceId = "default", AgentInstanceId = id });
        Write(Path.Combine(paths.AgentInstanceRoot(id), "manifest.json"), new AgentInstanceManifest
        {
            WorkspaceId = "default", AgentInstanceId = id, DisplayName = id,
            MainSessionId = main.SessionId, TemplateId = "global:general-assistant", Capabilities = capabilities ?? new()
        });
        return main.SessionId;
    }

    [TestMethod]
    public void ManageTasks_RejectsMissingDisabledAndFrozenManifests()
    {
        var agent = new AgentInstanceManifest { Capabilities = new() { AllowedToolIds = ["cap-manage-tasks"] } };
        Assert.IsTrue(StudioCliCatalog.CanManageTasks(agent));
        Assert.IsFalse(StudioCliCatalog.CanManageTasks(null));
        Assert.IsFalse(StudioCliCatalog.CanManageTasks(agent with { IsEnabled = false }));
        Assert.IsFalse(StudioCliCatalog.CanManageTasks(agent with { IsFrozen = true }));
        Assert.IsFalse(StudioCliCatalog.CanManageTasks(agent with { Capabilities = null! }));
        Assert.IsFalse(StudioCliCatalog.CanManageTasks(agent with { Capabilities = new() { AllowedToolIds = null! } }));
    }

    [TestMethod]
    public async Task ManageAgents_ApiDispatchesOnlyIntoTheTaskSession()
    {
        using var factory = new CustomWebApplicationFactory(services =>
        {
            foreach (var worker in services.Where(s => s.ServiceType == typeof(IHostedService) &&
                s.ImplementationType?.Name is "ChatExecutionWorker" or "TaskDispatcher").ToArray())
                services.Remove(worker);
        });
        factory.RegisterWorkspaceTestAdmin();
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var main = await CreateAgentAsync(services, "lead",
            capabilities: new() { AllowedToolIds = ["cap-manage-agents"] });
        var db = services.GetRequiredService<PlatformDbContext>();
        db.WorkspaceTasks.Add(new() { WorkspaceId = "default", TaskId = MineId, Version = 1,
            Title = "crew task", Status = WorkspaceTaskStatus.Ready });
        await db.SaveChangesAsync();

        var tool = services.GetRequiredService<ManageAgentsTool>();
        var result = await tool.ExecuteAsync(new()
        {
            ToolCallId = "test", ArgumentsJson = JsonSerializer.Serialize(new
            {
                action = "batch_spawn", operation_id = "api", bound_task_id = MineId,
                workers = new[] { new { name = "Coder", role_tag = "coder", clone_from_agent_id = "lead" } }
            }),
            Context = new()
            {
                WorkspaceId = "default", AgentInstanceId = "lead", SessionId = main, PermissionEvidence = new("test", "allowed"),
                ExecutionIdentity = new() { Kind = RuntimeExecutionKind.ConversationTurn, ConversationId = main,
                    RunId = "api", TraceId = null, VerifiedWebUserId = "admin" }
            }
        });
        Assert.IsTrue(result.Success, result.Error);
        Assert.AreSame<object>(services.GetRequiredService<IFleetStatusReader>(), services.GetRequiredService<IFleetTelemetryProvider>());
        var receipt = JsonSerializer.Deserialize<JsonElement>(result.Output!);
        Assert.AreEqual("host_worker", receipt.GetProperty("telemetry").GetProperty("max_concurrency_scope").GetString());
        var id = receipt.GetProperty("spawned")[0].GetProperty("agent_id").GetString()!;
        Assert.IsFalse(await db.ChatExecutionCommands.AnyAsync(c => c.AgentInstanceId == id));
        await services.GetRequiredService<TaskCommandService>().ApplyCommandAsync("default", MineId, TaskCommand.Assign, 1, id);
        var item = (await services.GetRequiredService<TaskDispatchOutboxStore>().PeekPendingOutboxAsync(DateTimeOffset.UtcNow)).Single();
        var dispatcher = ActivatorUtilities.CreateInstance<TaskDispatcher>(services);
        Assert.AreEqual(1, await dispatcher.ProcessOnceAsync(default));
        var inbox = services.GetRequiredService<PuddingCode.Abstractions.IMessageInbox>();
        var delivery = (await inbox.ListAsync(new()
        {
            Endpoint = new() { Kind = MessageEndpointKinds.Agent, Id = id, WorkspaceId = "default" },
            WorkspaceId = "default", IncludeDelivered = true
        })).Single();
        Assert.IsTrue(MessageDeliveryPolicy.RequiresCanonicalTurn(delivery.Metadata));
        await services.GetRequiredService<MessageDeliveryDispatcher>().HandleAsync(new InternalEvent
        {
            Type = "message.deliver", WorkspaceId = "default", AgentId = id,
            Payload = new MessageDeliverEventPayload
            {
                WorkspaceId = "default", RoomId = "default", MessageId = item.Envelope.MessageId,
                DeliveryId = delivery.DeliveryId, From = delivery.From, Target = delivery.Target,
                HandlingMode = delivery.HandlingMode, Content = delivery.Content, Metadata = delivery.Metadata
            }
        });
        db.ChangeTracker.Clear();
        var command = await db.ChatExecutionCommands.AsNoTracking().SingleAsync(c => c.AgentInstanceId == id);
        var key = new ScopedSessionKey("default", "admin", SessionScope.TaskBound, id, MineId);
        Assert.AreEqual(key.TaskSessionId(), command.SessionId);
        Assert.AreEqual("admin", command.UserId);
        Assert.IsFalse(await db.ChatExecutionCommands.AnyAsync(c => c.SessionId == main));
    }

    [TestMethod]
    public void ManageAgents_RequiresAnEnabledResidentAndAnExplicitGrant()
    {
        var grant = new AgentInstanceManifest { Capabilities = new() { AllowedToolIds = ["CAP-MANAGE-AGENTS"] } };
        Assert.IsTrue(StudioCliCatalog.CanManageAgents(grant));
        Assert.IsTrue(StudioCliCatalog.CanManageTasks(grant));
        Assert.IsTrue(StudioCliCatalog.CanManageTasks(new() { Capabilities = new() }));
        Assert.IsFalse(StudioCliCatalog.CanManageAgents(grant with { Lifecycle = "TaskBound" }));
        Assert.IsFalse(StudioCliCatalog.CanManageAgents(grant with { IsFrozen = true }));
        Assert.IsFalse(StudioCliCatalog.CanManageAgents(grant with { IsEnabled = false }));
        Assert.IsFalse(StudioCliCatalog.CanManageAgents(grant with { Capabilities = grant.Capabilities with { AllowTools = false } }));
        Assert.IsFalse(StudioCliCatalog.CanManageAgents(grant with { Capabilities = new() { AllowedToolIds = ["cap-manage-tasks"] } }));
    }

    [TestMethod]
    [DataRow("crew")]
    [DataRow("authorized")]
    [DataRow("no-cap")]
    [DataRow("tools-disabled")]
    [DataRow("feature-disabled")]
    [DataRow("delegated")]
    public async Task ManageTasks_ResidentChatsAndInternalPeersUseTheBoardIndependentlyOfCrewGrant(string scenario)
    {
        var delegated = scenario == "delegated";
        var allowed = scenario is not ("tools-disabled" or "feature-disabled");
        var manager = scenario == "crew";
        using var factory = new CustomWebApplicationFactory(services =>
        {
            services.PostConfigure<WorkspaceTaskFeatureOptions>(o => o.Enabled = scenario != "feature-disabled");
            // The test toggles auto dispatch and then assigns manually. No background
            // scheduler may claim the card between the Hub's read and conditional update.
            foreach (var worker in services.Where(s => s.ServiceType == typeof(IHostedService) &&
                s.ImplementationType?.Name is "ChatExecutionWorker" or "TaskDispatcher" or "TaskGateWorker"
                    or "TaskAutoDispatchWorker" or "TaskSchedulingCoordinator" or "TaskEventLedgerTailBridge"
                    or "StageAutonomousSchedulerWorker").ToArray())
                services.Remove(worker);
        });
        factory.RegisterWorkspaceTestAdmin();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var paths = services.GetRequiredService<PuddingDataPaths>();
        var db = services.GetRequiredService<PlatformDbContext>();
        var main = await CreateAgentAsync(services, "agy", capabilities: new()
        {
            AllowTools = scenario != "tools-disabled",
            AllowedToolIds = scenario switch
            {
                "no-cap" => ["cap-manage-tasks-extra"],
                "crew" => [],
                "delegated" => [],
                _ => ["CAP-MANAGE-TASKS"]
            }
        });
        await CreateAgentAsync(services, "requester");
        File.WriteAllText(paths.SystemConfigFile("studio-cli.json"), JsonSerializer.Serialize(new[] {
            new StudioCliInstallation("default", "agy", "admin", "antigravity", Executable: StudioCliCatalog.ResolveNodeExecutable())
        }, JsonSerializerOptions.Web));
        db.WorkspaceTasks.Add(new() { TaskId = BoardIds["foreign"], WorkspaceId = "other", Title = "foreign" });
        if (scenario is "no-cap" or "delegated")
            db.WorkspaceTasks.Add(new() { TaskId = BoardIds["ready"], WorkspaceId = "default",
                Title = "verified", Version = 1, Status = WorkspaceTaskStatus.Ready });
        await db.SaveChangesAsync();
        if (scenario is "no-cap" or "delegated")
        {
            var criteria = """[{"id":"A","requirement":"产物存在","kind":"file-evidence"}]""";
            var checks = """[{"checkId":"A","criterionId":"A","definitionHash":"hash","inputFingerprint":"v1","kind":"file-evidence"}]""";
            var reports = """[{"checkId":"A","criterionId":"A","definitionHash":"hash","runnerId":"goal-check-runner","status":"passed","evidenceRefs":["file:report.md"],"inputFingerprint":"v1"}]""";
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO task_acceptance_evidence(workspace_id,task_id,task_version,verification_id,criteria_json,checks_json,reports_json)
                VALUES ('default',{BoardIds["ready"]},1,'verified-receipt',{criteria},{checks},{reports})
                """);
        }
        var project = Directory.CreateDirectory(Path.Combine(paths.DataRoot, "manager")).FullName;
        if (scenario == "crew")
            await services.GetRequiredService<WorkspaceAgentFileService>().SetManagementGrantAsync("default", "agy", true, operatorUserId: "admin");
        services.GetRequiredService<IWorkspaceProjectRootCache>().Set("default", project);
        File.WriteAllText(Path.Combine(project, "acp"), AcpFixture);
        var facts = delegated ? new Dictionary<string, string>
        {
            [MessageFabricTurnMetadata.IsIngress] = "true", [MessageFabricTurnMetadata.FromKind] = "agent",
            [MessageFabricTurnMetadata.FromId] = "requester", [MessageFabricTurnMetadata.MessageId] = "incoming",
            [MessageFabricTurnMetadata.CausationId] = "parent"
        } : null;
        var text = scenario is "no-cap" or "delegated" ? "check manager extra actions" : "check manager";
        if (scenario == "authorized")
        {
            text += " with images";
            File.WriteAllBytes(Path.Combine(project, "card.png"), Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="));
        }
        await services.GetRequiredService<ISubmitTurnHandler>().HandleAsync(new SubmitTurnCommand(main, "default",
            "admin", "request", "incoming", new RecipientRequest { Type = "agent", AgentIds = ["agy"] },
            [new ContentPart { Type = "text", Text = text }], facts) { IsTrustedMessageFabricIngress = delegated }, default);
        var lease = (await services.GetRequiredService<IExecutionLeaseStore>().TryAcquireAsync("test", TimeSpan.FromMinutes(1), default))!;
        await services.GetRequiredService<IExecutionJournal>().StartRunAsync(lease, "snapshot", new("started", "turn.started", 1,
            "default", lease.TurnId, lease.CommandId, lease.RunId, null, null, null, null, JsonSerializer.SerializeToElement(new { })), default);
        var bridge = services.GetRequiredService<IAgentRuntimeBridgeFactory<TurnExecutionContext>>().Bind(
            new TurnExecutionContext(main, "default", lease.TurnId, lease.CommandId, lease.RunId,
                "agy", null, text, "admin", null, null, null, new() { ProviderId = "test", ProfileId = "test", ModelId = "test" },
                null, null, 30, null, null, null, new(default), null, null)
            {
                TraceId = null, HubLease = lease, IsCliMainSession = !delegated,
                InvocationOrigin = delegated ? new BridgeOrigin.AgentDelegation("parent") : new BridgeOrigin.UserChat(),
                ExecutionProvider = services.GetRequiredService<StudioCliCatalog>().Resolve("default", "agy", "admin")
            });
        var execution = bridge.ExecuteAsync(new(bridge.Turn, text), default).ToListAsync().AsTask();
        if (scenario == "crew")
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (!File.Exists(Path.Combine(project, "revoke")) && !execution.IsCompleted)
                await Task.Delay(25, timeout.Token);
            await services.GetRequiredService<WorkspaceAgentFileService>().SetManagementGrantAsync("default", "agy", false, operatorUserId: "admin");
            File.WriteAllText(Path.Combine(project, "revoked"), "");
        }
        var terminal = (await execution).Last();
        Assert.AreEqual(BridgeEventTypes.TurnCompleted, terminal.Type, terminal.Payload.ToString());
        var reply = terminal.Payload.GetProperty("reply").GetString()!;
        var result = JsonSerializer.Deserialize<JsonElement>(reply);
        Assert.AreEqual(allowed, result.GetProperty("permissions").GetString()!.Contains("manage_tasks"), reply);
        Assert.AreEqual(allowed, result.GetProperty("manager").GetBoolean(), reply);
        Assert.AreEqual(scenario == "crew", result.GetProperty("crew").GetBoolean(), reply);
        Assert.AreEqual(delegated || scenario == "tools-disabled" ? 1 : 16, result.GetProperty("budget").GetInt32(), reply);
        Assert.AreEqual(delegated ? 2 : 1, result.GetProperty("hops").GetInt32(), reply);
        Assert.IsTrue(result.GetProperty("compatible").GetBoolean(), reply);
        Assert.AreEqual(manager, result.GetProperty("hasSpend").GetBoolean(), reply);
        Assert.AreEqual(manager ? "host_worker" : "Forbidden", result.GetProperty("fleet").GetString(), reply);
        Assert.AreEqual("InvalidRequest", result.GetProperty("invalid").GetString(), reply);
        if (scenario == "authorized")
        {
            Assert.AreEqual("RateLimited", result.GetProperty("limit").GetString(), reply);
            Assert.IsTrue(result.GetProperty("imageRoundTrip").GetBoolean(), reply);
            Assert.AreEqual("Forbidden", result.GetProperty("foreignImage").GetString(), reply);
            StringAssert.Contains(result.GetProperty("badPath").GetString()!, "相对路径");
        }
        if (scenario == "crew")
        {
            Assert.AreEqual("TaskBound", result.GetProperty("lifecycle").GetString(), reply);
            Assert.AreEqual(2, result.GetProperty("crewPeers").GetInt32(), reply);
            Assert.IsTrue(result.GetProperty("focused").GetBoolean(), reply);
            Assert.IsTrue(result.GetProperty("receipts").GetBoolean(), reply);
            Assert.AreEqual("Forbidden", result.GetProperty("crewSend").GetString(), reply);
            Assert.AreEqual("Forbidden", result.GetProperty("revokedFleet").GetString(), reply);
            Assert.IsFalse(result.GetProperty("revokedSpend").GetBoolean(), reply);
            StringAssert.StartsWith(result.GetProperty("revokedSend").GetString()!, "cli-dm-");
            var sent = result.GetProperty("sent").EnumerateArray().Select(x => x.GetString()!).ToArray();
            Assert.AreEqual(3, sent.Where(id => id.StartsWith("cli-dm-")).Distinct().Count(), reply);
            var delivery = services.GetRequiredService<ICliPeerReplyDelivery>();
            foreach (var requestId in sent)
                await delivery.DeliverAsync("default", "admin", "requester", "agy", requestId, "reply-" + requestId, default);
            var mailbox = new StudioCliPeerMailbox(bridge.Turn, services.GetRequiredService<StudioCliCatalog>(),
                services.GetRequiredService<IServiceScopeFactory>(), lease);
            var inbox = await mailbox.InboxAsync([new("requester", "requester", "api")], 50, default, repliesOnly: true);
            CollectionAssert.AreEqual(sent.Select(StudioCliPeerMailbox.ReplyId).ToArray(), inbox.Select(m => m.MessageId).ToArray());
            Assert.AreEqual(4, await db.ConversationEvents.CountAsync(e => e.TurnId == lease.TurnId &&
                e.Type == "cli.peer.sending"), reply);
            Assert.AreEqual(2, result.GetProperty("workers").GetInt32(), reply);
            Assert.AreEqual(2, result.GetProperty("reclaimed").GetInt32(), reply);
            Assert.AreEqual("Forbidden", result.GetProperty("spoof").GetString(), reply);
            Assert.AreEqual("Forbidden", result.GetProperty("revoked").GetString(), reply);
            Assert.AreEqual(1, result.GetProperty("revokedTasks").GetProperty("total").GetInt32(), reply);
        }
        else if (!delegated) Assert.AreEqual("Forbidden", result.GetProperty("ungranted").GetString(), reply);
        Assert.AreEqual(delegated, result.GetProperty("assigned").GetBoolean(), reply);
        Assert.AreEqual(allowed, result.GetProperty("prompt").GetBoolean(), reply);
        Assert.AreEqual(allowed, result.GetProperty("dispatchHint").GetBoolean(), reply);
        var audit = await db.ConversationEvents.AsNoTracking().Where(e => e.TurnId == lease.TurnId &&
            e.Type == "cli.hub.call" && e.AgentId == "agy").Select(e => e.Payload).ToListAsync();
        var outcomes = audit.Select(s => JsonSerializer.Deserialize<JsonElement>(s))
            .Where(e => e.GetProperty("method").GetString() == "manage_tasks")
            .Select(e => e.GetProperty("outcome").GetString()).ToList();
        Assert.Contains("requested", outcomes);
        Assert.Contains("Forbidden", outcomes);
        Assert.IsFalse(audit.Any(s => s.Contains("public comment")));
        if (!allowed)
        {
            Assert.AreEqual("Forbidden", result.GetProperty("create").GetString(), reply);
            Assert.AreEqual("Forbidden", result.GetProperty("grant").GetString(), reply);
            Assert.IsFalse(await db.TaskPeerAccessEvents.AnyAsync());
            Assert.IsFalse(await db.WorkspaceTasks.AnyAsync(t => t.WorkspaceId == "default"));
            return;
        }
        Assert.IsTrue(result.GetProperty("grant").GetBoolean(), reply);
        Assert.IsFalse(result.GetProperty("retryGrant").GetBoolean(), reply);
        Assert.IsFalse(result.GetProperty("revoke").GetBoolean(), reply);
        Assert.AreEqual("InvalidRequest", result.GetProperty("missingAgent").GetString(), reply);
        var access = await db.TaskPeerAccessEvents.OrderBy(e => e.Id).ToListAsync();
        CollectionAssert.AreEqual(new[] { true, false }, access.Select(e => e.Granted).ToArray());
        Assert.IsTrue(access.All(e => e.WorkspaceId == "default" && e.ManagerId == "agy" && e.AgentId == "requester"));
        Assert.AreEqual("default", result.GetProperty("create").GetString(), reply);
        Assert.AreEqual("test card", result.GetProperty("get").GetString(), reply);
        StringAssert.Contains(result.GetProperty("missingNumber").GetString()!, "可见候选为 " + result.GetProperty("displayKey").GetString() + "。", reply);
        Assert.IsTrue(result.GetProperty("optedIn").GetBoolean(), reply);
        Assert.IsTrue(result.TryGetProperty("optedOut", out var optedOut), reply);
        Assert.IsFalse(optedOut.GetBoolean(), reply);
        Assert.AreEqual(scenario is "no-cap" or "delegated" ? 2 : 1, result.GetProperty("total").GetInt32(), reply);
        Assert.AreEqual("agy", result.GetProperty("author").GetString(), reply);
        Assert.AreEqual("public comment", result.GetProperty("comment").GetString(), reply);
        Assert.AreEqual("Ready", result.GetProperty("update").GetString(), reply);
        Assert.AreEqual("Reserved", result.GetProperty("assign").GetString(), reply);
        Assert.AreEqual("agy", result.GetProperty("postAssignAuthor").GetString(), reply);
        Assert.AreEqual("Blocked", result.GetProperty("stop").GetString(), reply);
        Assert.AreEqual("InvalidRequest", result.GetProperty("unknown").GetString(), reply);
        Assert.AreEqual("CompletionRequiresGate", result.GetProperty("complete").GetString(), reply);
        Assert.AreEqual("TaskCannotHardDelete", result.GetProperty("delete").GetString(), reply);
        Assert.AreEqual("TaskNotFoundOrNotYours", result.GetProperty("foreignComment").GetString(), reply);
        Assert.AreEqual("InvalidRequest", result.GetProperty("spoofComment").GetString(), reply);
        foreach (var denial in result.GetProperty("denied").EnumerateArray())
            Assert.AreEqual("Forbidden", denial.GetString(), reply);
        if (scenario is "delegated" or "no-cap")
        {
            Assert.IsTrue(result.GetProperty("deleted").GetBoolean(), reply);
            Assert.AreEqual(2, result.GetProperty("cancelled").GetInt32(), reply);
            Assert.AreEqual(JsonValueKind.Number, result.GetProperty("verification").ValueKind, reply);
            Assert.AreEqual(202, result.GetProperty("verification").GetInt32(), reply);
            Assert.AreEqual("OperationConflict", result.GetProperty("staleReceipt").GetString(), reply);
            Assert.AreEqual("Completed", result.GetProperty("accepted").GetString(), reply);
            Assert.IsTrue(await db.WorkspaceTasks.AnyAsync(t => t.TaskId == BoardIds["ready"] &&
                t.Status == WorkspaceTaskStatus.Completed && t.UpdatedBy == "agy"));
            Assert.AreEqual(2, await db.WorkspaceTasks.CountAsync(t => t.WorkspaceId == "default" && t.Status == WorkspaceTaskStatus.Cancelled));
            Assert.IsTrue(await db.WorkspaceTasks.AnyAsync(t => t.WorkspaceId == "default" && t.CurrentGateRunId != null));
        }
        var saved = await db.WorkspaceTasks.AsNoTracking().SingleAsync(t => t.WorkspaceId == "default" && t.Title == "edited");
        Assert.AreEqual(("agy", "agy", "edited", WorkspaceTaskStatus.Blocked),
            (saved.CreatedBy, saved.UpdatedBy, saved.Title, saved.Status));
        Assert.AreEqual("foreign", (await db.WorkspaceTasks.AsNoTracking().SingleAsync(t => t.WorkspaceId == "other")).Title);
    }

    private const string MineId = "abcdef01000000000000000000000001";
    private static readonly Dictionary<string, string> BoardIds = new()
    {
        ["mine"] = MineId, ["second"] = new('b', 32), ["theirs"] = new('c', 32),
        ["foreign"] = new('d', 32), ["missing"] = new('e', 32),
        ["ready"] = "abcdef01000000000000000000000002",
        ["closed"] = new('1', 32), ["deferred"] = new('2', 32), ["shared"] = new('3', 32)
    };

    [TestMethod]
    [DataRow(true, null)]
    [DataRow(true, MineId)]
    [DataRow(false, null)]
    public Task PeerBoard_UsesLiveAssignmentAndTurnScopeEvenWithNoSendBudget(bool enabled, string? boundTaskId) =>
        VerifyDelegationAsync(false, new StudioHubBudgetOptions(MessageBudget: 0),
            boardEnabled: enabled, boundTaskId: boundTaskId);

    [TestMethod]
    public Task PeerBoard_LimitsNewCommentsAcrossCardsAndAllowsRetriesAtCapacity() =>
        VerifyDelegationAsync(false, boardEnabled: true, checkCommentLimit: true);

    [TestMethod]
    public Task PeerBoard_RegisteredPeerCanReadAndCommentButCannotClaimOrSubmit() =>
        VerifyDelegationAsync(false, boardEnabled: true, checkPeerAccess: true);

    [TestMethod]
    public Task PeerBoard_RegisteredBoundPeerCanPostDeliveryWithoutBoardAccess() =>
        VerifyDelegationAsync(false, boardEnabled: true, checkPeerAccess: true, boundTaskId: BoardIds["shared"]);

    [TestMethod]
    public Task PeerBoard_ReadOnlyAccountCannotWriteThroughPeerGrant() =>
        VerifyDelegationAsync(false, boardEnabled: true, checkPeerAccess: true, boundTaskId: BoardIds["shared"],
            readOnlyAccount: true);

    private static void SeedBoard(PlatformDbContext db)
    {
        foreach (var (name, ws, agent) in new[] { ("mine", "default", "agy"), ("second", "default", "agy"),
            ("theirs", "default", "codex"), ("foreign", "other", "agy") })
        {
            var id = BoardIds[name];
            db.WorkspaceTasks.Add(new() { TaskId = id, WorkspaceId = ws, Title = "card-" + name,
                Status = WorkspaceTaskStatus.InProgress, ActiveAssignmentId = "a-" + id, AcceptanceCriteria = "run tests" });
            db.TaskAssignmentAttempts.Add(new() { AttemptId = "a-" + id, TaskId = id, WorkspaceId = ws,
                AgentId = agent, Status = AssignmentAttemptStatus.InProgress });
        }
        foreach (var status in new[] { WorkspaceTaskStatus.Ready, WorkspaceTaskStatus.Closed, WorkspaceTaskStatus.Deferred })
            db.WorkspaceTasks.Add(new() { TaskId = BoardIds[status.ToString().ToLowerInvariant()], WorkspaceId = "default",
                Title = "not assigned", PreferredAgentId = "agy", Status = status });
    }

    private static void AssertTaskAccess(JsonElement card, string mode, bool granted, params string[] actions)
    {
        Assert.AreEqual(mode, card.GetProperty("accessMode").GetString());
        Assert.AreEqual(granted, card.GetProperty("peerAccessGranted").GetBoolean());
        CollectionAssert.AreEqual(actions, card.GetProperty("allowedActions").EnumerateArray().Select(x => x.GetString()).ToArray());
        Assert.IsFalse(card.TryGetProperty("canManage", out _));
    }

    private static async Task AssertBoardAsync(PlatformDbContext db, string turnId, JsonElement result, bool enabled, string? boundTaskId)
    {
        Assert.AreEqual(enabled, result.GetProperty("advertised").GetBoolean());
        Assert.AreEqual(enabled, result.GetProperty("prompt").GetBoolean());
        if (!enabled)
        {
            Assert.AreEqual("Forbidden", result.GetProperty("get").ToString());
            Assert.AreEqual("TaskCommentDenied", result.GetProperty("post").ToString());
            Assert.IsFalse(await db.TaskComments.AnyAsync());
            return;
        }
        var card = result.GetProperty("get");
        Assert.AreEqual("card-mine", card.GetProperty("title").GetString());
        Assert.AreEqual("run tests", card.GetProperty("acceptanceCriteria").GetString());
        Assert.AreEqual("InProgress", card.GetProperty("status").GetString());
        Assert.IsFalse(card.GetProperty("readOnly").GetBoolean());
        AssertTaskAccess(card, "assignee", false, "get", "comments", "comment");
        Assert.AreEqual(MineId, card.GetProperty("taskId").GetString());
        Assert.AreEqual("InvalidTaskId", result.GetProperty("tooShort").GetString());
        var bound = boundTaskId != null;
        Assert.AreEqual(bound ? "TaskOutsideTurn" : "card-second", result.GetProperty("second").GetString());
        Assert.AreEqual(bound ? MineId : "AmbiguousTaskId", result.GetProperty("prefix").GetString());
        Assert.AreEqual(!bound, result.GetProperty("boardAccess").GetBoolean());
        Assert.AreEqual(bound ? "TaskOutsideTurn" : "Closed", result.GetProperty("closed").GetString());
        Assert.AreEqual(bound ? "TaskOutsideTurn" : "Deferred", result.GetProperty("deferred").GetString());
        Assert.AreEqual(bound ? "TaskOutsideTurn" : "card-theirs", result.GetProperty("otherTitle").GetString());
        foreach (var error in result.GetProperty("hidden").EnumerateArray())
            Assert.AreEqual(bound ? "TaskOutsideTurn" : "TaskNotFoundOrNotYours", error.GetString());
        var ready = result.GetProperty("ready");
        if (bound) Assert.AreEqual("TaskOutsideTurn", ready.GetString());
        else
        {
            Assert.AreEqual(BoardIds["ready"], ready.GetProperty("taskId").GetString());
            Assert.IsTrue(ready.GetProperty("readOnly").GetBoolean());
            AssertTaskAccess(ready, "manager", false, "get", "comments");
            AssertTaskAccess(result.GetProperty("deniedAccess"), "none", false);
        }
        Assert.AreEqual("OperationConflict", result.GetProperty("conflict").GetString());
        foreach (var error in result.GetProperty("invalid").EnumerateArray())
            Assert.AreEqual("InvalidRequest", error.ToString());
        foreach (var error in result.GetProperty("denied").EnumerateArray())
            Assert.AreEqual(bound ? "TaskOutsideTurn" : "TaskNotFoundOrNotYours", error.ToString());
        var row = await db.TaskComments.AsNoTracking().SingleAsync();
        Assert.AreEqual(("default", MineId, TaskCommentAuthorKind.Agent, "agy", "checked @codex"),
            (row.WorkspaceId, row.TaskId, row.AuthorKind, row.AuthorId, row.Content));
        Assert.AreEqual(row.CommentId, result.GetProperty("post").GetProperty("commentId").GetString());
        Assert.AreEqual(row.CommentId, result.GetProperty("retry").GetProperty("commentId").GetString());
        var audit = await db.ConversationEvents.Where(e => e.TurnId == turnId && e.Type == "cli.hub.call")
            .Select(e => e.Payload).ToListAsync();
        Assert.IsTrue(audit.Any(p => p.Contains("task_comment") && p.Contains("requested")));
        Assert.IsTrue(audit.Any(p => p.Contains("task_get") && p.Contains(bound ? "TaskOutsideTurn" : "AmbiguousTaskId")));
        Assert.IsFalse(audit.Any(p => p.Contains("checked") || p.Contains("card-mine") || p.Contains(MineId)));
    }

    private static async Task AssertCommentLimitAsync(PlatformDbContext db, string turnId, JsonElement result)
    {
        Assert.AreEqual("TaskNotFoundOrNotYours", result.GetProperty("denied").ToString());
        Assert.AreEqual("RateLimited", result.GetProperty("sixth").ToString());
        Assert.AreEqual("RateLimited", result.GetProperty("seventh").ToString());
        var ids = result.GetProperty("posted").EnumerateArray().Select(p => p.GetProperty("commentId").GetString()).ToArray();
        Assert.AreEqual(5, ids.Distinct().Count());
        Assert.AreEqual(ids[0], result.GetProperty("earlyRetry").GetProperty("commentId").GetString());
        var retry = result.GetProperty("lateRetry");
        Assert.AreEqual(JsonValueKind.Object, retry.ValueKind, retry.ToString());
        Assert.AreEqual(ids[1], retry.GetProperty("commentId").GetString());
        Assert.AreEqual("OperationConflict", result.GetProperty("conflict").ToString());
        Assert.AreEqual("card-second", result.GetProperty("readAfterLimit").GetProperty("title").GetString());
        Assert.AreEqual(1, result.GetProperty("messageBudget").GetInt32());
        var rows = await db.TaskComments.AsNoTracking().ToListAsync();
        CollectionAssert.AreEquivalent(ids, rows.Select(c => c.CommentId).ToArray());
        Assert.AreEqual(BoardIds["second"], rows.Single(c => c.CommentId == ids[1]).TaskId);
        var audit = await db.ConversationEvents.Where(e => e.TurnId == turnId && e.Type == "cli.hub.call")
            .Select(e => e.Payload).ToListAsync();
        Assert.AreEqual(2, audit.Count(p => p.Contains("task_comment") && p.Contains("RateLimited")));
        Assert.IsFalse(audit.Any(p => p.Contains("checked") || p.Contains("overflow")));
    }

    [TestMethod]
    public Task PeerBoard_AssignDispatchAndExplicitClaimUsesLiveLease() =>
        VerifyDelegationAsync(false, boardEnabled: true, checkClaim: true);

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task PeerBoard_DirectClaimCanSubmitOwnDeliveryForVerification(bool bindAtAssignment) =>
        VerifyDelegationAsync(false, boardEnabled: true, checkClaim: true, directSubmission: true,
            bindAtAssignment: bindAtAssignment);

    private static async Task VerifyDelegationAsync(bool fanOut, StudioHubBudgetOptions? configuredBudget = null,
        bool useProject = false, bool? boardEnabled = null, string? boundTaskId = null, bool checkCommentLimit = false,
        bool checkClaim = false, bool checkPeerAccess = false, bool directSubmission = false, bool bindAtAssignment = false,
        bool readOnlyAccount = false)
    {
        var text = checkPeerAccess ? "check board access" : directSubmission ? "check board claim direct" : checkClaim ? "check board claim" :
            checkCommentLimit ? "check board limit" : boardEnabled.HasValue ? "check board" : "check";
        var effectiveBudget = (configuredBudget ?? StudioHubBudgetOptions.Default).Normalized();
        using var factory = new CustomWebApplicationFactory(services =>
        {
            if (checkClaim)
                foreach (var worker in services.Where(s => s.ServiceType == typeof(IHostedService)
                    && s.ImplementationType == typeof(TaskDispatcher)).ToArray()) services.Remove(worker);
            if (boardEnabled.HasValue)
                services.PostConfigure<WorkspaceTaskFeatureOptions>(o => o.Enabled = boardEnabled.Value);
            if (readOnlyAccount) services.AddSingleton(Mock.Of<IAgentManagementGrantChecker>());
            foreach (var entry in services.Where(e => e.ServiceType == typeof(IHostedService) &&
                e.ImplementationType?.Name == "ChatExecutionWorker").ToArray()) services.Remove(entry);
            if (configuredBudget != null)
            {
                foreach (var entry in services.Where(e => e.ServiceType == typeof(StudioHubBudgetOptions)).ToArray())
                    services.Remove(entry);
                services.AddSingleton(effectiveBudget);
            }
        });
        factory.RegisterWorkspaceTestAdmin();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var paths = services.GetRequiredService<PuddingDataPaths>();
        var db = services.GetRequiredService<PlatformDbContext>();
        var origin = await CreateAgentAsync(services, "requester");
        var main = await CreateAgentAsync(services, "agy");
        var destination = await CreateAgentAsync(services, "codex");
        await CreateAgentAsync(services, "unrelated");
        await CreateAgentAsync(services, "private", "other");
        var node = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs", "node.exe");
        File.WriteAllText(paths.SystemConfigFile("studio-cli.json"), JsonSerializer.Serialize(new[] {
            new StudioCliInstallation("default", "agy", "admin", "antigravity", Executable: node),
            new StudioCliInstallation("default", "codex", "admin", "codex", Executable: node)
        }, JsonSerializerOptions.Web));
        db.RoomMessages.Add(new() { MessageId = "assignment", WorkspaceId = "default", ConversationId = origin,
            FromKind = "agent", FromId = "requester", CausationId = "parent" });
        string[] targets = fanOut ? ["agy", "codex", "private"] : ["agy"];
        foreach (var target in targets)
            db.MessageDeliveries.Add(new() { DeliveryId = "delivery-" + target, MessageId = "assignment",
                TargetKind = "agent", TargetId = target, Status = MessageDeliveryStatuses.Delivered });
        // Discovery of another resident must not expose a separate conversation's messages.
        db.RoomMessages.Add(new() { MessageId = "other-assignment", WorkspaceId = "default", ConversationId = origin,
            FromKind = "agent", FromId = "requester", CausationId = "other-parent" });
        db.MessageDeliveries.Add(new() { DeliveryId = "other-delivery", MessageId = "other-assignment",
            TargetKind = "agent", TargetId = "unrelated", Status = MessageDeliveryStatuses.Delivered });
        var oldMessageId = StudioCliPeerMailbox.MessageId("unrelated-turn");
        var oldMessage = StudioCliPeerMailbox.Envelope("default", main, oldMessageId,
            new("unrelated", "Unrelated", "api"), new("agy", "Agy", "antigravity"), "unrelated private message", false);
        db.ChatMessages.Add(new()
        {
            WorkspaceId = "default", SessionId = main, UserId = "admin", AgentInstanceId = "agy",
            MessageId = oldMessageId, Content = AgentContextEnvelopeRenderer.RenderForAgent(oldMessage)
        });
        if (boardEnabled.HasValue && !checkClaim) SeedBoard(db);
        if (checkPeerAccess)
            db.WorkspaceTasks.Add(new() { TaskId = BoardIds["shared"], WorkspaceId = "default", Title = "design",
                Status = WorkspaceTaskStatus.Ready, Version = 3 });
        await db.SaveChangesAsync();
        if (checkPeerAccess)
            await services.GetRequiredService<ITaskDiscussion>().SetPeerAccessAsync(
                "default", BoardIds["shared"], "agy", "requester", true, default);
        string? claimedId = null;
        async Task<TaskDto> ReadCard(string id)
        {
            var controller = ActivatorUtilities.CreateInstance<TaskController>(services);
            return (TaskDto)((OkObjectResult)(await controller.Get("default", id)).Result!).Value!;
        }
        if (checkClaim)
        {
            var store = services.GetRequiredService<SqliteWorkspaceTaskStore>();
            var task = await store.CreateTaskAsync(new CreateTaskRequest
                { WorkspaceId = "default", Title = "Claim from peer", PreferredAgentId = "codex",
                    AcceptanceCriteria = "Provide a tested change" });
            claimedId = task.TaskId;
            await db.WorkspaceTasks.Where(t => t.TaskId == claimedId)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, WorkspaceTaskStatus.Ready));
            await services.GetRequiredService<TaskCommandService>().ApplyCommandAsync(
                "default", claimedId, TaskCommand.Assign, task.Version, agentId: "agy",
                skipDispatch: directSubmission, worktree: bindAtAssignment ? paths.RuntimeRoot : null,
                branch: bindAtAssignment ? "feature/peer" : null);
            using var dispatcher = ActivatorUtilities.CreateInstance<TaskDispatcher>(services);
            Assert.AreEqual(directSubmission ? 0 : 1, await dispatcher.ProcessOnceAsync(default));
            var pending = await ReadCard(claimedId);
            Assert.AreEqual("Assigned", pending.Status);
            Assert.AreEqual("Ready", pending.ExecutionView!.BoardBucket);
            Assert.AreEqual("agy", pending.ExecutionView.AssignedPendingAgent);
        }
        var facts = new Dictionary<string, string>
        {
            [MessageFabricTurnMetadata.IsIngress] = "true", [MessageFabricTurnMetadata.FromKind] = "agent",
            [MessageFabricTurnMetadata.FromId] = "requester", [MessageFabricTurnMetadata.MessageId] = "assignment",
            [MessageFabricTurnMetadata.ConversationId] = origin, [MessageFabricTurnMetadata.CausationId] = "parent"
        };
        var replies = services.GetRequiredService<ICliPeerReplyDelivery>();
        await replies.DeliverAsync("default", "admin", "codex", "agy", "old-request", "old-private-reply", default);
        await services.GetRequiredService<ISubmitTurnHandler>().HandleAsync(new SubmitTurnCommand(main, "default",
            "admin", "request", "incoming", new RecipientRequest { Type = "agent", AgentIds = ["agy"] },
            [new ContentPart { Type = "text", Text = text }], facts) { IsTrustedMessageFabricIngress = true }, default);
        var lease = (await services.GetRequiredService<IExecutionLeaseStore>().TryAcquireAsync("test", TimeSpan.FromMinutes(1), default))!;
        await services.GetRequiredService<IExecutionJournal>().StartRunAsync(lease, "snapshot", new("started", "turn.started", 1,
            "default", lease.TurnId, lease.CommandId, lease.RunId, null, null, null, null, JsonSerializer.SerializeToElement(new { })), default);
        var catalog = services.GetRequiredService<StudioCliCatalog>();
        var context = new TurnExecutionContext(main, "default", lease.TurnId, lease.CommandId, lease.RunId,
            "agy", null, text, "admin", null, null, null, new() { ProviderId = "test", ProfileId = "test", ModelId = "test" },
            null, null, 20, null, null, null, new(default), null, null)
        {
            TraceId = null, HubLease = lease, ExecutionProvider = catalog.Resolve("default", "agy", "admin"),
            InvocationOrigin = new BridgeOrigin.AgentDelegation("parent"), AcceptedTaskId = boundTaskId
        };
        var project = useProject ? Directory.CreateDirectory(Path.Combine(paths.DataRoot, "peer project")).FullName : null;
        services.GetRequiredService<IWorkspaceProjectRootCache>().Set("default", project);
        var bridge = services.GetRequiredService<IAgentRuntimeBridgeFactory<TurnExecutionContext>>().Bind(context);
        // Visibility of already executed native/MCP tools never grants interactive approval rights.
        Assert.IsFalse(bridge.Capabilities.HasFlag(BridgeCapabilities.Approval));
        Assert.IsTrue(bridge.Capabilities.HasFlag(BridgeCapabilities.Tools | BridgeCapabilities.PublicProgress));
        var folder = project ?? Directory.CreateDirectory(Path.Combine(paths.RuntimeRoot, "cli-peer-work",
            ExternalToolRuntimeBridge.Key(lease.CommandId))).FullName;
        // Node runs the local ACP fixture. The hosted worker, MCP subprocess, Windows Job,
        // named pipe, Hub authorization, journal and acceptance store are real.
        File.WriteAllText(Path.Combine(folder, "acp"), AcpFixture.Replace("__CLAIM_ID__", claimedId));
        var events = new List<BridgeEvent>();
        await foreach (var evt in bridge.ExecuteAsync(new(bridge.Turn, text), default)) events.Add(evt);
        var terminal = events.Last();
        Assert.AreEqual(BridgeEventTypes.TurnCompleted, terminal.Type, terminal.Payload.ToString());
        var result = JsonSerializer.Deserialize<JsonElement>(terminal.Payload.GetProperty("reply").GetString()!);
        if (checkClaim)
        {
            Assert.AreEqual("InProgress", result.GetProperty("status").GetString(), result.ToString());
            Assert.AreEqual("InProgress", result.GetProperty("retry").GetString(), result.ToString());
            AssertTaskAccess(result.GetProperty("beforeClaim"), "assignee", false, "get", "comments", "comment", "claim");
            AssertTaskAccess(result.GetProperty("afterClaim"), "assignee", false,
                directSubmission ? ["get", "comments", "comment", "submit_verification"] : ["get", "comments", "comment"]);
            if (directSubmission)
            {
                Assert.AreEqual("Forbidden", result.GetProperty("early").GetString(), result.ToString());
                Assert.AreEqual("InvalidRequest", result.GetProperty("ordinary").GetString(), result.ToString());
                var gate = result.GetProperty("submit");
                Assert.AreEqual(JsonValueKind.Object, gate.ValueKind, result.ToString());
                Assert.IsFalse(string.IsNullOrWhiteSpace(gate.GetProperty("gateRunId").GetString()));
                var submitted = await db.WorkspaceTasks.AsNoTracking().SingleAsync(t => t.TaskId == claimedId);
                Assert.AreEqual(gate.GetProperty("gateRunId").GetString(), submitted.CurrentGateRunId);
                Assert.AreEqual(WorkspaceTaskStatus.InProgress, submitted.Status);
                var commands = services.GetRequiredService<TaskAgentCommandService>();
                Task<string?> Find(string sessionId, string runId) => commands.FindPeerAssignmentAsync(
                    "default", "agy", claimedId!, sessionId, runId, default, requireDirectClaim: true);
                Assert.AreEqual(submitted.ActiveAssignmentId, await Find(main, lease.RunId));
                var binding = await db.TaskExecutionBindings.AsNoTracking().SingleAsync(b => b.TaskId == claimedId);
                Assert.AreEqual(bindAtAssignment ? paths.RuntimeRoot : folder, binding.Worktree);
                Assert.AreEqual("feature/peer", binding.Branch);
                Assert.IsNull(await Find(main, "other-run"));
                Assert.IsNull(await Find("other-session", lease.RunId));
                return;
            }
            Assert.IsTrue(result.GetProperty("delivered").GetBoolean(), result.ToString());
            var task = await ReadCard(claimedId!);
            Assert.AreEqual("codex", task.PreferredAgentId);
            Assert.IsTrue(task.ExecutionView!.IsComplete);
            Assert.AreEqual("Running", task.ExecutionView.BoardBucket);
            var active = task.ExecutionView.ActiveExecutions.Single();
            Assert.AreEqual("agy", active.AgentId);
            Assert.AreEqual(lease.RunId, active.RunId);
            Assert.AreEqual(folder, active.Worktree);
            Assert.AreEqual("feature/peer", active.Branch);
            Assert.AreEqual(1, await db.TaskEvents.CountAsync(e => e.TaskId == claimedId && e.EventType == TaskEventType.TaskAccepted));
            return;
        }
        if (boardEnabled.HasValue)
        {
            if (checkPeerAccess)
            {
                var id = BoardIds["shared"];
                var card = result.GetProperty("card");
                Assert.AreEqual(id, card.GetProperty("taskId").GetString());
                Assert.IsTrue(card.GetProperty("readOnly").GetBoolean());
                AssertTaskAccess(card, "peer_collaborator", true, readOnlyAccount ? ["get", "comments"] : ["get", "comments", "comment"]);
                if (readOnlyAccount)
                {
                    Assert.AreEqual("TaskCommentDenied", result.GetProperty("scopedDelivery").GetString());
                    Assert.AreEqual("TaskCommentDenied", result.GetProperty("sixth").GetString());
                    Assert.IsFalse(await db.TaskComments.AnyAsync());
                    return;
                }
                if (boundTaskId == null)
                    Assert.IsTrue(result.GetProperty("other").GetProperty("readOnly").GetBoolean());
                else
                {
                    Assert.IsFalse(result.GetProperty("boardAccess").GetBoolean());
                    StringAssert.Contains(result.GetProperty("dispatchHint").GetString()!, "管理主会话或建卡方");
                    StringAssert.Contains(result.GetProperty("dispatchHint").GetString()!, "grant_peer_access");
                    Assert.AreEqual("TaskOutsideTurn", result.GetProperty("other").GetString());
                    Assert.AreEqual("TaskOutsideTurn", result.GetProperty("crossCard").GetString());
                    Assert.AreEqual("Forbidden", result.GetProperty("update").GetString());
                    Assert.IsTrue(result.GetProperty("scopedDelivery").GetProperty("deliverable").GetBoolean());
                }
                Assert.AreEqual("TaskNotFoundOrNotYours", result.GetProperty("claim").GetString());
                Assert.AreEqual("Forbidden", result.GetProperty("submit").GetString());
                Assert.AreEqual("InvalidRequest", result.GetProperty("oversize").GetString());
                Assert.AreEqual("RateLimited", result.GetProperty("sixth").GetString());
                Assert.AreEqual(result.GetProperty("first").GetString(), result.GetProperty("retry").GetString());
                var posts = await db.TaskComments.Where(c => c.TaskId == id && c.AuthorId == "agy").ToListAsync();
                Assert.HasCount(5, posts);
                var delivery = result.GetProperty("first").GetString();
                Assert.IsTrue(await db.TaskPostDetails.AnyAsync(d => d.CommentId == delivery && d.Deliverable));
                Assert.AreEqual(16000, posts.Single(c => c.CommentId == result.GetProperty("first").GetString()).Content.Length);
                var saved = await db.WorkspaceTasks.AsNoTracking().SingleAsync(t => t.TaskId == id);
                Assert.AreEqual(WorkspaceTaskStatus.Ready, saved.Status);
                Assert.AreEqual(3, saved.Version);
                Assert.IsNull(saved.ActiveAssignmentId);
                Assert.IsNull(saved.PreferredAgentId);
                Assert.IsFalse(await db.TaskAssignmentAttempts.AnyAsync(a => a.TaskId == id));
            }
            else if (checkCommentLimit) await AssertCommentLimitAsync(db, lease.TurnId, result);
            else await AssertBoardAsync(db, lease.TurnId, result, boardEnabled.Value, boundTaskId);
            return;
        }
        Assert.AreEqual(folder, result.GetProperty("cwd").GetString());
        Assert.AreEqual(folder, result.GetProperty("directory").GetString());
        Assert.AreEqual("agy", result.GetProperty("self").GetString());
        Assert.AreEqual(effectiveBudget.MessageBudget, result.GetProperty("initialMessageBudget").GetInt32());
        Assert.AreEqual(effectiveBudget.HopBudget, result.GetProperty("initialHopBudget").GetInt32());
        string[] expected = ["requester", "codex", "unrelated"];
        CollectionAssert.AreEquivalent(expected, result.GetProperty("peerIds").EnumerateArray().Select(p => p.GetString()).ToArray());
        var peers = result.GetProperty("peers").EnumerateArray().ToArray();
        CollectionAssert.AreEquivalent(expected, peers.Select(p => p.GetProperty("identity").GetProperty("agentId").GetString()).ToArray());
        Assert.IsTrue(result.GetProperty("isolated").GetBoolean());
        Assert.AreEqual("Forbidden", result.GetProperty("selfSend").GetString());
        Assert.AreEqual("current_turn", result.GetProperty("peerScope").GetString());
        Assert.AreEqual("Forbidden", result.GetProperty("fleet").GetString());
        foreach (var peer in peers)
        {
            Assert.AreEqual("current_turn", peer.GetProperty("peerScope").GetString());
            Assert.AreEqual("Resident", peer.GetProperty("lifecycle").GetString());
            Assert.IsFalse(peer.TryGetProperty("today_spend", out _));
            Assert.IsFalse(peer.TryGetProperty("quota_health", out _));
        }
        StringAssert.StartsWith(result.GetProperty("outside").GetString()!, "Forbidden");
        StringAssert.Contains(result.GetProperty("outside").GetString()!, "hub_list_peers");

        if (effectiveBudget.MessageBudget == 0)
        {
            var zeroBudgetDenial = result.GetProperty("sent").GetString()!;
            StringAssert.StartsWith(zeroBudgetDenial, "MessageBudgetExceeded");
            StringAssert.Contains(zeroBudgetDenial, "remainingMessageBudget=0");
            StringAssert.Contains(zeroBudgetDenial, $"remainingHopBudget={effectiveBudget.HopBudget}");
            Assert.AreEqual(0, result.GetProperty("remaining").GetInt32());
            Assert.IsFalse(await db.ChatExecutionCommands.AnyAsync(c => c.SessionId == destination));
            return;
        }

        var sent = StudioCliPeerMailbox.MessageId(lease.TurnId);
        Assert.AreEqual(sent, result.GetProperty("sent").GetString());
        Assert.AreEqual(sent, result.GetProperty("retry").GetString());
        Assert.AreEqual(effectiveBudget.MessageBudget - 1, result.GetProperty("remaining").GetInt32());
        var child = await db.ChatExecutionCommands.AsNoTracking().SingleAsync(c => c.SessionId == destination);
        Assert.AreEqual(sent, child.UserMessageId);
        Assert.AreEqual("admin", child.UserId);
        Assert.AreEqual(main, JsonSerializer.Deserialize<Dictionary<string, string>>(child.MetadataJson!)![MessageFabricTurnMetadata.ConversationId]);
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var mailbox = new StudioCliPeerMailbox(bridge.Turn, catalog, scopes, lease, effectiveBudget);
        var roster = await mailbox.ReadAsync(true, default);
        Assert.IsEmpty(roster.Replies);

        if (effectiveBudget.MessageBudget == 1)
        {
            var budgetDenial = result.GetProperty("second").GetString()!;
            StringAssert.StartsWith(budgetDenial, "MessageBudgetExceeded");
            StringAssert.Contains(budgetDenial, "remainingMessageBudget=0");
            StringAssert.Contains(budgetDenial, $"remainingHopBudget={effectiveBudget.HopBudget}");
            StringAssert.Contains(budgetDenial, "operationId");
            await replies.DeliverAsync("default", "admin", "codex", "agy", sent, "current-reply", default);
            Assert.AreEqual("current-reply", (await mailbox.InboxAsync(roster.Contacts, 50, default)).Single().Text);
        }
        else
        {
            var secondSent = StudioCliPeerMailbox.MessageId(lease.TurnId, "second");
            Assert.AreEqual(secondSent, result.GetProperty("second").GetString());
            Assert.AreEqual(effectiveBudget.MessageBudget - 2, result.GetProperty("remainingAfterSecond").GetInt32());
            var requesterChild = await db.ChatExecutionCommands.AsNoTracking().SingleAsync(c => c.SessionId == origin);
            Assert.AreEqual(secondSent, requesterChild.UserMessageId);
            Assert.AreEqual("admin", requesterChild.UserId);
            var thirdDenial = result.GetProperty("third").GetString()!;
            StringAssert.StartsWith(thirdDenial, "MessageBudgetExceeded");
            StringAssert.Contains(thirdDenial, "remainingMessageBudget=0");
            StringAssert.Contains(thirdDenial, $"remainingHopBudget={effectiveBudget.HopBudget}");
            Assert.AreEqual(1, await db.ChatExecutionCommands.CountAsync(c => c.SessionId == destination));

            await replies.DeliverAsync("default", "admin", "codex", "agy", sent, "first-reply", default);
            await replies.DeliverAsync("default", "admin", "requester", "agy", secondSent, "second-reply", default);
            var inboxTexts = (await mailbox.InboxAsync(roster.Contacts, 50, default)).Select(i => i.Text).ToArray();
            CollectionAssert.AreEqual(new[] { "first-reply", "second-reply" }, inboxTexts);
        }

        var forged = bridge.Turn with { Origin = new BridgeOrigin.AgentDelegation("wrong-parent") };
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            new StudioCliPeerMailbox(forged, catalog, scopes, lease, effectiveBudget).ReadAsync(true, default));

        // A direct relay keeps the original requester, and consumes a forwarding hop.
        var next = (await services.GetRequiredService<IExecutionLeaseStore>().TryAcquireAsync("relay", TimeSpan.FromMinutes(1), default))!;
        Assert.AreEqual(child.CommandId, next.CommandId);
        var relay = new BridgeTurn(new("default", "codex", "admin", destination, "cli:codex",
            catalog.Resolve("default", "codex", "admin").Revision), next.TurnId, next.CommandId, next.RunId,
            new BridgeOrigin.AgentDelegation(lease.CommandId));
        var relayMailbox = new StudioCliPeerMailbox(relay, catalog, scopes, next, effectiveBudget);
        await using var mount = await new StudioChatHubTurn(relay, paths, scopes, relayMailbox, next,
            services.GetRequiredService<PuddingAgentHub.HubPairRateLimit>(), effectiveBudget)
            .OpenAsync("助手", next.ExpiresAt, default, peerDirectory: folder);
        var session = mount.Session;
        CollectionAssert.AreEquivalent(new[] { "agy", "requester", "unrelated" }, session.Scope.PeerIds.ToArray());
        Assert.AreEqual(effectiveBudget.HopBudget - 1, session.Scope.HopBudget);
        Assert.AreEqual(effectiveBudget.MessageBudget, session.Scope.MessageBudget);
        Assert.AreEqual(HubPermissions.Discover | HubPermissions.ReadInbox | HubPermissions.Send |
            HubPermissions.AssignedTasks | HubPermissions.ManageTasks,
            session.Scope.Permissions);
        Assert.IsNull(session.PreviousPublicTurnId);
        Assert.IsNull(session.InboxSummary);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => session.ReadHistory(
            new(session.Scope.Principal, destination, null, next.TurnId), default));

        // Per-turn budget override can expand message budget, while hop budget remains capped by RemainingHops.
        if (effectiveBudget.MessageBudget > 1)
        {
            await using var overridden = await new StudioChatHubTurn(relay, paths, scopes, relayMailbox, next,
                services.GetRequiredService<PuddingAgentHub.HubPairRateLimit>(), effectiveBudget)
                .OpenAsync("助手", next.ExpiresAt, default, peerDirectory: folder,
                    budgetOverride: new StudioHubBudgetOptions(MessageBudget: 3, HopBudget: effectiveBudget.HopBudget + 2));
            Assert.AreEqual(3, overridden.Session.Scope.MessageBudget);
            Assert.AreEqual(effectiveBudget.HopBudget - 1, overridden.Session.Scope.HopBudget);
        }
    }

    private static readonly string AcpFixture = AcpHubFixture.Discovery + """
        const { createInterface } = require('node:readline');
        const { spawn } = require('node:child_process');
        const send = data => console.log(JSON.stringify({jsonrpc:'2.0', ...data}));
        let mount;
        createInterface({input:process.stdin}).on('line', async line => {
          const {method, id, params} = JSON.parse(line);
          if (method === 'initialize') send({id,result:{protocolVersion:1}});
          if (method === 'session/new' || method === 'session/load') {
            if (method === 'session/load' && params.sessionId !== 'fresh') throw new Error('unexpected thread');
            [mount] = params.mcpServers;
            discoverHub(params.mcpServers);
            send({id,result:{sessionId:'fresh'}});
          }
          if (method !== 'session/prompt') return;
          const prompt = params.prompt[0].text;
          if (prompt.includes('inspect peer prompt') || prompt.includes('inspect main prompt')) {
            const text = prompt.includes('inspect peer prompt first') && !prompt.includes('上轮答复')
              ? '已核对卡 a35e14b3，规格见 Docs/spec.md' : prompt;
            send({method:'session/update',params:{sessionId:'fresh',update:{sessionUpdate:'agent_message_chunk',
              content:{type:'text',text}}}});
            send({id,result:{stopReason:'end_turn'}});
            return;
          }
          const advertised = mount.args.includes('--assigned-tasks');
          // A modified MCP client must not bypass the host capability check.
          if (prompt.includes('check board') && !advertised) mount.args.push('--assigned-tasks');
          const manager = mount.args.includes('--manage-tasks');
          const crew = mount.args.includes('--manage-agents');
          // Force discovery even without a grant. The pipe must still reject the write.
          if (prompt.includes('check manager')) {
            if (!manager) mount.args.push('--manage-tasks');
            if (!crew) mount.args.push('--manage-agents');
          }
          const hub = spawn(mount.command, mount.args, {windowsHide:true});
          const lines = createInterface({input:hub.stdout})[Symbol.asyncIterator]();
          async function call(name, args={}, raw=false) {
            hub.stdin.write(JSON.stringify({jsonrpc:'2.0',id:1,method:'tools/call',params:{name,arguments:args}})+'\n');
            const {result} = JSON.parse((await lines.next()).value);
            if (raw) return result;
            return result.isError ? result.content[0].text : JSON.parse(result.content[0].text);
          }
          async function sendTo(to, operationId='op') {
            const response = await call('hub_send_message',{operationId,to,text:'review'});
            return response.messageId ?? response;
          }
          const who = await call('hub_whoami');
          if (prompt.includes('check user question')) {
            const form = {title:'Release', description:'Confirm release date', questions:[
              {id:'time', kind:'single_select', prompt:'When?', required:true, options:[{id:'now',label:'Now',recommended:true}]}]};
            const spoof = await call('ask_user_question', {...form,agentId:'other'});
            const result = typeof spoof === 'string' ? await call('ask_user_question', form) : 'unexpected route';
            hub.stdin.end();
            send({method:'session/update',params:{sessionId:'fresh',update:{sessionUpdate:'agent_message_chunk',
              content:{type:'text',text:JSON.stringify(result)}}}});
            send({id,result:{stopReason:'end_turn'}});
            return;
          }
          if (prompt.includes('check manager')) {
            const manage = args => call('manage_tasks', args);
            const withImages = prompt.includes('check manager with images');
            const pictures = withImages ? {description:'shot {{image:1}}',images:['card.png']} : {};
            const created = await manage({action:'create',title:'test card',priority:'p1',auto_dispatch_enabled:true,...pictures});
            const report = {manager, crew, permissions:who.permissions, assigned:advertised, prompt:prompt.includes('manage_tasks'),
              dispatchHint:prompt.includes('hub_list_peers 查看同伴忙闲') && prompt.includes('叠单'),
              create:created.task?.workspace_id ?? created};
            const grant = {action:'grant_peer_access',task_id:created.task?.task_id ?? (__BOARD_IDS__).foreign,agent_id:'requester'};
            const registration = {...grant,worktree:process.cwd(),branch:'feature/peer'};
            const access = await manage(registration);
            report.grant = access.granted ?? access;
            if (created.task) {
              report.retryGrant = (await manage(registration)).changed;
              report.revoke = (await manage({...grant,action:'revoke_peer_access'})).granted;
              report.missingAgent = await manage({...grant,agent_id:'missing'});
            }
            const list = args => call('hub_list_peers', args);
            const peers = await list({});
            const fleet = await list({detail:'fleet'});
            const peer = peers[0];
            report.budget = who.messageBudget;
            report.hops = who.hopBudget;
            report.compatible = Array.isArray(peers) && JSON.stringify(peers) === JSON.stringify(await list({detail:'peers'}))
              && peer.identity.agentId === 'requester' && peer.lifecycle === 'Resident' && peer.status === 'idle'
              && ['identity','displayName','role','source','online','peerScope','write_scopes'].every(key => key in peer)
              && !('bound_task_id' in peer);
            report.hasSpend = 'today_spend' in peer && 'quota_health' in peer;
            report.fleet = fleet.telemetry?.max_concurrency_scope ?? fleet;
            report.invalid = await list({detail:'peers', workspace_id:'other'});
            const agents = args => call('manage_agents', args);
            if (!crew && !advertised) report.ungranted = await agents({action:'list_templates'});
            if (created.task) {
              if (crew) {
                const bound_task_id = created.task.task_id;
                const members = await agents({action:'batch_spawn',bound_task_id,operation_id:'crew-test',
                  workers:[{clone_from_agent_id:'agy',name:'Worker',role_tag:'coder',count:2}]});
                report.lifecycle = members.spawned?.[0].lifecycle ?? members;
                report.workers = (await agents({action:'list_agents_in_task',bound_task_id})).agents?.length;
                report.spoof = await agents({action:'list_templates',actor_id:'other'});
                const focus = await list({detail:'fleet',task_id:bound_task_id});
                const team = (await list({})).filter(p => p.lifecycle === 'TaskBound' && p.bound_task_id === bound_task_id);
                report.crewPeers = team.length;
                report.focused = focus.telemetry?.focus_task_spend?.currency === 'CNY' && focus.peers?.length === 3
                  && team.every(p => p.role_tag === 'coder' && p.today_spend.currency === 'CNY');
                report.crewSend = await sendTo(members.spawned[0].agent_id,'hidden');
                const reclaimed = await agents({action:'batch_reclaim',bound_task_id,reason:'done'});
                report.reclaimed = reclaimed.reclaimed?.length;
                report.receipts = members.telemetry?.agents_summary.task_bound === 2
                  && reclaimed.telemetry?.agents_summary.task_bound === 0;
              }
              const {task_id} = created.task;
              report.optedIn = created.task.auto_dispatch_enabled;
              const act = (action, fields={}) => manage({action,task_id,...fields});
              const foreign = (__BOARD_IDS__).foreign;
              if (withImages) {
                const patch = await act('update',{expected_version:created.task.version,
                  acceptance_criteria:'verify {{image:1}}',images:['card.png']});
                const read = await act('get');
                const artifact_id = read.attachedImages?.[0]?.artifactId;
                const frame = await call('manage_tasks',{action:'read_image',task_id,artifact_id},true);
                report.imageRoundTrip = !!artifact_id && created.task.description.includes(artifact_id)
                  && patch.task?.acceptance_criteria.includes(artifact_id) && frame.content.length === 2
                  && frame.content[1].type === 'image' && frame.content[1].data.startsWith('iVBOR')
                  && !frame.content[0].text.includes('taskImageContent');
                report.foreignImage = await act('read_image',{task_id:foreign,artifact_id});
                report.badPath = await act('update',{images:['../card.png']});
              }
              const displayKey = report.displayKey = created.task.displayKey;
              report.get = (await act('get',{task_id:displayKey.slice(1)})).task?.title;
              report.missingNumber = await act('get',{task_id:displayKey+'_99'});
              report.total = (await manage({action:'list'})).total;
              report.author = (await act('comment',{task_id:created.task.displayKey,content:'public comment'})).author_id;
              report.comment = (await act('comments')).items?.[0]?.content;
              report.unknown = await act('get',{unknown:true});
              report.denied = [await act('get',{task_id:foreign}), await act('update',{task_id:foreign,title:'changed'}),
                await manage({...grant,task_id:foreign}), await manage({...grant,actor_id:'spoof'}),
                await act('delete',{task_id:foreign}),
                await act('update',{title:'changed',depends_on_task_ids:[foreign]}),
                await manage({action:'batch_update',task_ids:[task_id,foreign],priority:'p0'}),
                await manage({action:'create',workspace_id:'other',title:'changed'})];
              report.foreignComment = await act('comment',{task_id:foreign,content:'private'});
              report.spoofComment = await act('comment',{actor_id:'other',content:'spoof'});
              report.complete = await act('update',{status:'Completed'});
              const {version} = (await act('get')).task;
              const edited = await act('update',{expected_version:version,status:'Ready',title:'edited',auto_dispatch_enabled:false});
              report.optedOut = edited.task?.auto_dispatch_enabled;
              report.update = edited.task?.status ?? edited;
              report.delete = await act('delete');
              const assigned = await manage({command:'assign',task_id:displayKey,agent_id:'requester',expected_version:edited.task?.version});
              report.assign = assigned.task?.status ?? assigned;
              report.postAssignAuthor = (await act('comment',{content:'after assignment'})).author_id;
              const stopped = await act('stop_execution',{task_id:displayKey,expected_version:assigned.task?.version});
              report.stop = stopped.task?.status ?? stopped;
              if (crew) {
                report.sent = [];
                for (let i=0;i<3;i++) report.sent.push(await sendTo('requester','dm-'+i));
                const fs = require('node:fs');
                fs.writeFileSync('revoke', '');
                const end = Date.now() + 30000;
                while (!fs.existsSync('revoked') && Date.now() < end) await new Promise(r => setTimeout(r, 25));
                report.revoked = await agents({action:'list_agents_in_task',bound_task_id:task_id});
                report.revokedTasks = await manage({action:'list'});
                report.revokedSend = await sendTo('requester','after');
                report.revokedFleet = await list({detail:'fleet'});
                report.revokedSpend = 'today_spend' in (await list({}))[0];
              } else if (prompt.includes('extra actions')) {
                const create = async title => (await manage({action:'create',title,acceptance_criteria:'evidence'})).task.task_id;
                report.deleted = await manage({action:'delete',task_id:await create('discard')});
                await create('cancel 1');
                await create('cancel 2');
                report.cancelled = (await manage({action:'bulk_cancel',status:'Backlog',reason:'test'})).cancelled_count;
                const review = await create('verify');
                const ready = await manage({action:'update',task_id:review,status:'Ready'});
                const post = await manage({action:'comment',task_id:review,content:'evidence',deliverable:true});
                const submitted = await manage({action:'submit_verification',task_id:review,
                  expected_version:ready.task.version,deliverable_id:post.comment_id});
                report.verification = submitted.status_code ?? submitted;
                const verified = await manage({action:'get',task_id:(__BOARD_IDS__).ready});
                const accept = {action:'accept',task_id:verified.task.task_id,expected_version:verified.task.version};
                report.staleReceipt = await manage({...accept,expected_verification_id:'different-receipt'});
                const accepted = await manage({...accept,expected_verification_id:verified.verification_id});
                report.accepted = accepted.task?.status ?? accepted;
              } else {
                for (let i=0;i<11;i++) report.limit = await sendTo('requester','rate-'+i);
              }
            }
            hub.stdin.end();
            send({method:'session/update',params:{sessionId:'fresh',update:{sessionUpdate:'agent_message_chunk',
              content:{type:'text',text:JSON.stringify(report)}}}});
            send({id,result:{stopReason:'end_turn'}});
            return;
          }
          if (prompt.includes('check board')) {
            const ids = __BOARD_IDS__;
            const get = taskId => call('task_get',{taskId:ids[taskId] ?? taskId});
            const post = ({taskId='mine', ...extra}={}) => call('task_comment',{
              taskId:ids[taskId] ?? taskId,operationId:'test',content:'checked @codex',...extra});
            const board = {advertised, boardAccess:manager, prompt:prompt.includes('task_comment') && prompt.includes('task_get')};
            const checkClaim = prompt.includes('check board claim');
            const checkLimit = prompt.includes('check board limit');
            const checkAccess = prompt.includes('check board access');
            if (checkAccess) {
              const taskId = ids.shared;
              board.card = await get(taskId.slice(0,8));
              board.other = await get('theirs');
              if (who.taskId) {
                const denied = await call('manage_tasks',{action:'grant_peer_access',task_id:taskId,agent_id:'agy'},true);
                board.dispatchHint = denied.content[1].text;
              }
              const claim = {taskId,expectedVersion:3};
              board.claim = await call('task_claim',claim);
              board.oversize = await post({taskId,content:'x'.repeat(16001)});
              const first = {taskId,content:'x'.repeat(16000),deliverable:true};
              board.first = (await post(first)).commentId;
              board.submit = await call('task_submit_verification',{...claim,resultSummary:'done',deliverableId:board.first});
              if (who.taskId) {
                const manage = args => call('manage_tasks',{action:'comment',task_id:taskId,content:'peer evidence',...args});
                board.crossCard = await manage({task_id:ids.mine});
                board.update = await manage({action:'update'});
                board.scopedDelivery = await manage({deliverable:true});
              } else await post({taskId,operationId:'two'});
              for (const operationId of ['three','four','five']) await post({taskId,operationId});
              board.sixth = await post({taskId,operationId:'six'});
              board.retry = (await post(first)).commentId;
            } else if (checkClaim) {
              const byId = await get('__CLAIM_ID__');
              const card = await get(byId.displayKey);
              const args = {taskId:card.taskId,expectedVersion:card.version,worktree:process.cwd(),branch:'feature/peer'};
              const direct = prompt.includes('check board claim direct');
              const submit = (expectedVersion,deliverableId) => call('task_submit_verification',
                {taskId:card.taskId,expectedVersion,deliverableId,resultSummary:'done'});
              if (direct) board.early = await submit(card.version,'unclaimed');
              const first = await call('task_claim',{...args,taskId:card.displayKey});
              const retry = await call('task_claim',args);
              board.beforeClaim = card;
              board.afterClaim = await get(card.taskId);
              Object.assign(board,{status:first.status ?? first,retry:retry.status ?? retry});
              if (direct) {
                const ordinary = await post({taskId:card.taskId,operationId:'ordinary'});
                board.ordinary = await submit(first.version,ordinary.commentId);
                const delivery = await post({taskId:card.taskId,deliverable:true});
                board.submit = await submit((await get(card.taskId)).version,delivery.commentId);
              } else {
                const delivery = await post({taskId:card.taskId,deliverable:true});
                board.delivered = !!delivery.commentId;
              }
            } else if (checkLimit) {
              board.denied = await post({taskId:'theirs'});
              board.posted = [await post()];
              board.earlyRetry = await post();
              // Reusing an operation on a different assigned card is a new comment.
              board.posted.push(await post({taskId:'second'}));
              for (const operationId of ['three','four','five']) board.posted.push(await post({operationId}));
              board.sixth = await post({operationId:'overflow'});
              board.lateRetry = await post({taskId:'second'});
              board.conflict = await post({content:'changed'});
              board.seventh = await post({taskId:'second', operationId:'overflow'});
              board.readAfterLimit = await get('second');
              board.messageBudget = (await call('hub_whoami')).messageBudget;
            } else {
              board.get = await get('mine');
              board.post = await post();
            }
            if (advertised && !checkLimit && !checkClaim && !checkAccess) {
              const second = await get(ids.second.slice(0,8));
              board.second = second.title ?? second;
              const prefix = await get(ids.mine.slice(0,8));
              board.prefix = prefix.taskId ?? prefix;
              board.tooShort = await get(ids.mine.slice(0,7));
              board.ready = await get('ready');
              const closed = await get('closed'), deferred = await get('deferred'), other = await get('theirs');
              board.closed = closed.status ?? closed;
              board.deferred = deferred.status ?? deferred;
              board.otherTitle = other.title ?? other;
              board.retry = await post();
              board.conflict = await post({content:'changed'});
              board.invalid = [await post({authorId:'codex'}), await post({content:' '}),
                await post({mention:'codex'}), await post({operationId:null}), await post({content:undefined}),
                await post({content:'x'.repeat(16001)}), await post({operationId:''}),
                await call('task_get',{workspaceId:'other',taskId:'foreign'})];
              board.hidden = [await get(ids.theirs.slice(0,8)), await get('foreign'), await get('missing')];
              board.deniedAccess = (await call('task_get',{taskId:ids.missing},true)).structuredContent;
              board.denied = [await post({taskId:ids.mine.slice(0,8)})];
              for (const taskId of ['theirs','foreign','ready','missing'])
                board.denied.push(await post({taskId}));
              if (who.taskId) board.denied.push(await post({taskId:'second'}));
            }
            hub.stdin.end();
            send({method:'session/update',params:{sessionId:'fresh',update:{sessionUpdate:'agent_message_chunk',
              content:{type:'text',text:JSON.stringify(board)}}}});
            send({id,result:{stopReason:'end_turn'}});
            return;
          }
          if (prompt.includes('check cwd')) {
            hub.stdin.end();
            send({method:'session/update',params:{sessionId:'fresh',update:{sessionUpdate:'agent_message_chunk',
              content:{type:'text',text:!advertised && process.cwd() === who.workingDirectory ? process.cwd() : 'unexpected mount'}}}});
            send({id,result:{stopReason:'end_turn'}});
            return;
          }
          const result = {
            cwd:process.cwd(), directory:who.workingDirectory,
            self:who.principal.agentId, peerIds:who.peerIds, peerScope:who.peerScope,
            initialMessageBudget:who.messageBudget, initialHopBudget:who.hopBudget,
            peers:await call('hub_list_peers'), fleet:await call('hub_list_peers',{detail:'fleet'}),
            isolated:prompt.includes('平台负责回传') &&
              (who.messageBudget > 0 ? prompt.includes('hub_send_message') : prompt.includes('不能向其他同伴发信')) &&
              !prompt.includes('old-private-reply') && !prompt.includes('公开历史交接') &&
              !prompt.includes('【本机工具范围】') && (await call('hub_read_inbox')).length === 0,
            selfSend:await sendTo(who.principal.agentId), outside:await sendTo('private'),
            sent:await sendTo('codex'),
            remaining:(await call('hub_whoami')).messageBudget
          };
          if (who.peerIds.includes('codex') && who.messageBudget > 0) {
            result.retry = await sendTo('codex');
            result.second = await sendTo('requester','second');
            result.remainingAfterSecond = (await call('hub_whoami')).messageBudget;
            if (who.messageBudget > 1) {
              result.third = await sendTo('codex','third');
            }
          }
          hub.stdin.end();
          send({method:'session/update',params:{sessionId:'fresh',update:{sessionUpdate:'agent_message_chunk',
            content:{type:'text',text:JSON.stringify(result)}}}});
          send({id,result:{stopReason:'end_turn'}});
        });
        """.Replace("__BOARD_IDS__", JsonSerializer.Serialize(BoardIds));
}
