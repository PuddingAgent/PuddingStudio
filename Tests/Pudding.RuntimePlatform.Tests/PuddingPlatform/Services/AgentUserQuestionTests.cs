using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using PuddingChatScope;
using PuddingCode.Abstractions;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCode.Tools;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Dtos;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Execution;
using PuddingRuntime.Services.Tools;

namespace PuddingPlatformTests.Services;

[TestClass]
[TestCategory("Component.PuddingPlatform")]
public sealed class AgentUserQuestionTests
{
    private static readonly AskUserQuestionArgs Form = new()
    {
        Title = "发布策略", Description = "请确认上线方式", Images = [new("/api/files/att_01", "预览")],
        Questions = [
            new("q1", "single_select", "时间", true, [new("now", "现在", true), new("later", "稍后")]),
            new("q2", "multi_select", "渠道", false, [new("app", "手机"), new("web", "网页", true)]),
            new("q3", "free_text", "备注", Placeholder: "可留空")]
    };
    private static readonly QuestionAnswerRequest Answer = new("key", [
        new("q1", ["now"]), new("q2", ["app", "web"], "周末勿扰"), new("q3", FreeText: "关注稳定性")]);
    private static readonly QuestionOrigin Origin = new("ws", "agent", "session", "user", "api", "task");
    private readonly ConcurrentQueue<InternalEvent> events = new();
    private readonly string file = Path.Combine(Path.GetTempPath(), $"question-{Guid.NewGuid():N}.db");
    private ServiceProvider services = null!;
    private IServiceScope scope = null!;
    private PlatformDbContext Db => scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
    private AgentUserQuestionService Questions => scope.ServiceProvider.GetRequiredService<AgentUserQuestionService>();

    [TestInitialize]
    public async Task SetUp()
    {
        var bus = new Mock<IInternalEventBus>();
        bus.Setup(b => b.PublishAsync(It.IsAny<InternalEvent>(), It.IsAny<CancellationToken>()))
            .Callback<InternalEvent, CancellationToken>((e, _) => events.Enqueue(e)).Returns(Task.CompletedTask);
        var catalog = new Mock<IWorkspaceAgentCatalog>();
        catalog.Setup(c => c.ListAgentsAsync("ws", It.IsAny<CancellationToken>())).ReturnsAsync(
            new WorkspaceAgentDto[] { new("agent", "agent", null, "助手", null, null, null, "session",
                null, null, null, true, false, default, default) });
        var binding = new Mock<IRuntimeBridgeBindingResolver>();
        binding.Setup(r => r.Resolve("ws", "agent", "user")).Returns(() =>
            cli ? new("cli:codex", "rev") : RuntimeBridgeProviderBinding.BuiltIn);
        var sessions = new Mock<ISessionRepository>();
        sessions.Setup(s => s.GetAsync("session", It.IsAny<CancellationToken>())).ReturnsAsync(
            new SessionRecord { SessionId = "session", WorkspaceId = "ws", OwnerUserId = "user",
                AgentTemplateId = "template", AgentInstanceId = "agent", ChannelId = "chat" });
        services = new ServiceCollection().AddLogging()
            .AddSingleton(sessions.Object).AddSingleton(Mock.Of<IScopedChatSessionService>())
            .AddDbContext<PlatformDbContext>(o => o.UseSqlite($"Data Source={file};Pooling=False"))
            .AddSingleton(bus.Object).AddSingleton(catalog.Object).AddSingleton(binding.Object)
            .AddSingleton<ICommittedEventSignal, CommittedEventSignal>()
            .AddScoped<IConversationAcceptanceStore, ConversationAcceptanceStore>()
            .AddScoped<AgentUserQuestionService>()
            .AddScoped<IAgentUserQuestionDispatcher>(sp => sp.GetRequiredService<AgentUserQuestionService>())
            .AddSingleton<AskUserQuestionTool>().AddSingleton<SqliteExecutionLeaseStore>().BuildServiceProvider(true);
        scope = services.CreateScope();
        await Db.Database.EnsureCreatedAsync();
        await Db.Database.ExecuteSqlRawAsync("DROP TABLE agent_user_questions");
        await AgentUserQuestionEntity.EnsureCreatedAsync(Db, default);
        await AgentUserQuestionEntity.EnsureCreatedAsync(Db, default);
        Db.Workspaces.Add(new() { WorkspaceId = "ws", Slug = "ws", Team = new() { TeamId = "test" } });
        foreach (var user in new[] { "user", "other" })
            Db.AppUsers.Add(new() { UserId = user, UserType = UserType.Admin, Username = user, Email = user + "@test" });
        await Db.SaveChangesAsync();
    }
    private bool cli;

    [TestCleanup]
    public async Task CleanUp()
    {
        scope.Dispose();
        await services.DisposeAsync();
        File.Delete(file);
    }

    private AgentUserQuestionsController Controller(string user = "user") => new(Questions, Questions)
    {
        ControllerContext = new()
        {
            HttpContext = new DefaultHttpContext { User = new(new ClaimsIdentity([new Claim("sub", user)], "test")) }
        }
    };

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void QuestionVisibleAtColdStart(bool main)
    {
        var catalog = new[] { "search_tools", "ask_user_question", "other" }.Select(name =>
            new LlmToolDefinition { Name = name, Description = name, Parameters = new([], []) }).ToArray();
        var plan = ToolExposurePlanner.CreatePlan(catalog, activationThreshold: 1, mainAgent: main);
        CollectionAssert.AreEquivalent(new[] { "search_tools", "ask_user_question" },
            plan.VisibleTools.Select(t => t.Name).ToArray());
    }

    [TestMethod]
    public async Task ApiToolUsesTrustedRouteAndPublishesPendingForm()
    {
        var tool = services.GetRequiredService<AskUserQuestionTool>();
        Assert.AreEqual("ask_user_question", tool.Descriptor.ToolId);
        var schema = tool.Descriptor.Parameters.RawJsonSchema!.Value;
        Assert.AreEqual("boolean", schema.GetProperty("properties").GetProperty("questions").GetProperty("items")
            .GetProperty("properties").GetProperty("options").GetProperty("items").GetProperty("properties")
            .GetProperty("recommended").GetProperty("type").GetString());
        var result = await tool.ExecuteAsync(new()
        {
            ToolCallId = "call", ArgumentsJson = JsonSerializer.Serialize(Form, JsonSerializerOptions.Web),
            Context = new()
            {
                SessionId = "session", WorkspaceId = "ws", AgentInstanceId = "agent",
                ExecutionIdentity = new() { ConversationId = "session", RunId = "run", TraceId = null,
                    Kind = RuntimeExecutionKind.ConversationTurn, TaskBoardUserId = "user" }
            }
        });
        Assert.IsTrue(result.Success, result.Error);
        var sent = JsonSerializer.Deserialize<QuestionDispatched>(result.Output, JsonSerializerOptions.Web)!;
        Assert.AreEqual("pending", sent.Status);
        var q = (await Questions.ListAsync("user", null, "pending", default)).Single();
        Assert.AreEqual(sent.QuestionId, q.QuestionId);
        Assert.AreEqual("助手", q.AgentName);
        Assert.AreEqual("api", q.AgentSourceKind);
        Assert.IsTrue(q.Questions[0].AllowOther && q.Questions[1].AllowOther);
        Assert.IsTrue(q.Questions[0].Options![0].Recommended && q.Questions[1].Options![1].Recommended);
        Assert.AreEqual("可留空", q.Questions[2].Placeholder);
        Assert.AreEqual("预览", q.Images.Single().Caption);
        Assert.AreEqual("question.created", events.Single().Type);
        Assert.AreEqual("user", events.Single().Metadata!["userId"]);
        Assert.IsFalse(await Db.ChatExecutionCommands.AnyAsync());
        Assert.IsInstanceOfType<OkObjectResult>(await Controller().Get(sent.QuestionId, default));
        Assert.IsEmpty(await Questions.ListAsync("user", "another", "pending", default));
        Assert.IsEmpty(await Questions.ListAsync("other", null, "pending", default));
        Assert.IsInstanceOfType<NotFoundResult>(await Controller("other").Get(sent.QuestionId, default));
        Assert.IsInstanceOfType<NotFoundResult>(await Controller("other").Answer(sent.QuestionId, Answer, default));
    }

    [TestMethod]
    public async Task RejectsMalformedCardsAndInvalidSelectionsBeforeAcceptance()
    {
        foreach (var bad in new[] { Form with { Title = " " }, Form with { Description = "" },
            Form with { Questions = [] }, Form with { Questions = [Form.Questions[0], Form.Questions[0]] },
            Form with { Images = [new("javascript:alert(1)")] }, Form with { Questions = [new("a", "other", "x")] },
            Form with { Questions = [new("a", "single_select", "x", Options: [])] },
            Form with { Questions = [new("a", "multi_select", "x", Options: [new("1", "a"), new("1", "b")])] } })
            await Assert.ThrowsAsync<ArgumentException>(() => Questions.AskAsync(Origin, bad, default));
        var id = (await Questions.AskAsync(Origin, Form, default)).QuestionId;
        foreach (var bad in new QuestionAnswerRequest[] { new(""), new("k", []), new("k", [new("bad")]),
            new("k", [new("q1", ["unknown"])]), new("k", [new("q1", ["now", "later"])]),
            new("k", [new("q1", ["now"]), new("q1", ["now"])]), new("k", [new("q1", FreeText: "x")]),
            new("k", [new("q1", ["now"]), new("q3", ["invalid"])]) })
            Assert.IsInstanceOfType<BadRequestObjectResult>(await Controller().Answer(id, bad, default));
        Assert.IsFalse(await Db.ChatMessages.AnyAsync());
        Assert.AreEqual("pending", (await Questions.GetAsync("user", id, default))!.Status);
        Assert.IsInstanceOfType<OkObjectResult>(await Controller().Answer(id, new("k", [new("q1", [], "明天")]), default));
    }

    [TestMethod]
    public async Task OverrideFeedbackSupersedesPreselectedDraftAnswersAndEnforcesLength()
    {
        var id = (await Questions.AskAsync(Origin, Form, default)).QuestionId;
        Assert.IsInstanceOfType<BadRequestObjectResult>(await Controller().Answer(
            id, new("too-long", [], new string('x', 16001)), default));
        // Web AskUserQuestionCard pre-populates recommended options even when the user enters overrideFeedback.
        var ok = await Controller().Answer(id, new("override-with-drafts",
            [new("q1", ["now"]), new("q2", ["web"]), new("q3")], "先暂缓，明天上午再发布"), default);
        Assert.IsInstanceOfType<OkObjectResult>(ok);
        var message = await Db.ChatMessages.SingleAsync();
        StringAssert.Contains(message.Content, "整单意见");
        StringAssert.Contains(message.Content, "先暂缓，明天上午再发布");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task IdleWakesOriginalTurnAndReplaysOnlyTheWinningKey(bool useCli)
    {
        cli = useCli;
        var id = (await Questions.AskAsync(Origin with { SourceKind = cli ? "cli" : "api" }, Form, default)).QuestionId;
        var controller = Controller();
        controller.Request.Headers["X-Device-Id"] = "device";
        var first = (OkObjectResult)await controller.Answer(id, Answer, default);
        var receipt = (QuestionAnswerReceipt)first.Value!;
        Assert.AreEqual("woken", receipt.DeliveryState);
        Assert.AreEqual("session", receipt.TargetSessionId);
        Assert.AreEqual(receipt, ((OkObjectResult)await Controller().Answer(id, Answer, default)).Value);
        var conflict = (ConflictObjectResult)await Controller().Answer(id, new("second", OverrideFeedback: "其他意见"), default);
        Assert.AreEqual(409, conflict.StatusCode);
        var wire = JsonSerializer.SerializeToElement(conflict.Value, JsonSerializerOptions.Web);
        Assert.AreEqual("already_resolved", wire.GetProperty("code").GetString());
        Assert.AreEqual("already_resolved", wire.GetProperty("errorCode").GetString());
        Assert.AreEqual("mobile", wire.GetProperty("resolvedByClient").GetString());
        Assert.IsTrue(wire.GetProperty("resolvedAtUtc").TryGetDateTimeOffset(out _));
        var message = await Db.ChatMessages.SingleAsync();
        Assert.AreEqual("user", message.Role);
        Assert.AreEqual("user", message.UserId);
        Assert.AreEqual(receipt.DeliveredMessageId, message.MessageId);
        foreach (var text in new[] { "发布策略", "时间", "现在", "手机", "网页", "周末勿扰", "关注稳定性" })
            StringAssert.Contains(message.Content, text);
        var cmd = await Db.ChatExecutionCommands.SingleAsync();
        Assert.AreEqual("agent", cmd.AgentInstanceId);
        Assert.AreEqual("session", cmd.SessionId);
        Assert.AreEqual("ws", cmd.WorkspaceId);
        Assert.AreEqual(cli, cmd.ExecutionProviderJson?.Contains("cli:codex") == true);
        Assert.AreEqual(receipt.DeliveredMessageId, cmd.UserMessageId);
        Assert.IsEmpty(await Questions.ListAsync("user", null, "pending", default));
        CollectionAssert.AreEqual(new[] { "question.created", "question.answered", "attention.resolved" },
            events.Select(e => e.Type).ToArray());
        Assert.IsNotNull(await services.GetRequiredService<SqliteExecutionLeaseStore>()
            .TryAcquireAsync("worker", TimeSpan.FromMinutes(1), default));
    }

    [TestMethod]
    [DataRow("session")]
    [DataRow("another-session")]
    public async Task BusyAgentDefersOverrideUntilRunningTurnReleases(string busySession)
    {
        cli = true;
        var queue = services.GetRequiredService<SqliteExecutionLeaseStore>();
        await scope.ServiceProvider.GetRequiredService<IConversationAcceptanceStore>().AcceptBatchAsync(new()
        {
            ClientRequestId = "existing", ClientMessageId = "existing", Recipients = new() { Type = "agent", AgentIds = ["agent"] },
            Content = [new() { Type = "text", Text = "正在处理" }]
        }, "ws", busySession, "user", default);
        var active = await queue.TryAcquireAsync("first", TimeSpan.FromMinutes(1), default);
        Assert.IsNotNull(active);
        var id = (await Questions.AskAsync(Origin with { SourceKind = "cli" }, Form, default)).QuestionId;
        var result = await Questions.AnswerAsync("user", id, "web", new("key", [], "暂停发布"), default);
        Assert.AreEqual("queued", result.Receipt!.DeliveryState);
        Assert.IsNull(await queue.TryAcquireAsync("second", TimeSpan.FromMinutes(1), default));
        await queue.ReleaseAsync(active, RunStatus.Succeeded, default);
        var next = await queue.TryAcquireAsync("second", TimeSpan.FromMinutes(1), default);
        Assert.AreEqual("session", next!.ConversationId);
        var message = await Db.ChatMessages.SingleAsync(m => m.MessageId == result.Receipt.DeliveredMessageId);
        StringAssert.Contains(message.Content, "暂停发布");
    }

    [TestMethod]
    public async Task LostCliBindingDoesNotSilentlySendAnswerToApi()
    {
        var id = (await Questions.AskAsync(Origin with { SourceKind = "cli" }, Form, default)).QuestionId;
        var rejected = await Controller().Answer(id, Answer, default);
        Assert.AreEqual(503, ((ObjectResult)rejected).StatusCode);
        Assert.AreEqual("pending", (await Questions.GetAsync("user", id, default))!.Status);
        Assert.IsFalse(await Db.ChatMessages.AnyAsync());
    }

    [TestMethod]
    public async Task FailureInMessageInsertRollsBackResolution()
    {
        var id = (await Questions.AskAsync(Origin, Form, default)).QuestionId;
        await Db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER fail_insert BEFORE INSERT ON ChatMessages BEGIN SELECT RAISE(ABORT,'injected'); END;
            """);
        await Assert.ThrowsAsync<DbUpdateException>(() => Questions.AnswerAsync("user", id, "web", Answer, default));
        Assert.AreEqual("pending", (await Questions.GetAsync("user", id, default))!.Status);
        Assert.HasCount(1, events);
        Assert.IsFalse(await Db.ChatExecutionCommands.AnyAsync());
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ConcurrentDevicesHaveOneWinner(bool sameKey)
    {
        var id = (await Questions.AskAsync(Origin, Form, default)).QuestionId;
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(i => Task.Run(async () =>
        {
            using var concurrent = services.CreateScope();
            return await concurrent.ServiceProvider.GetRequiredService<AgentUserQuestionService>()
                .AnswerAsync("user", id, "web", Answer with { IdempotencyKey = sameKey ? "retry" : i.ToString() }, default);
        })));
        Assert.AreEqual(sameKey ? 4 : 1, results.Count(r => r.Receipt != null));
        Assert.AreEqual(sameKey ? 0 : 3, results.Count(r => r.Conflict != null));
        Assert.AreEqual(1, results.Where(r => r.Receipt != null).Select(r => r.Receipt).Distinct().Count());
        Assert.AreEqual(1, await Db.ChatMessages.CountAsync());
        Assert.AreEqual(1, await Db.ChatExecutionCommands.CountAsync());
        Assert.HasCount(3, events);
    }
}
