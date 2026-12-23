using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using PuddingChatScope;
using PuddingCode.Abstractions;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Agents;
using PuddingPlatform.Services.Tasks;
using PuddingRuntime.Services.Messaging;

namespace PuddingWebApiTests;

[TestClass, DoNotParallelize, TestCategory("Component.PuddingWebApi")]
public sealed class TaskLaunchHttpTests
{
    [TestMethod]
    public async Task Launch_HttpToFabricToFirstTurn_UsesAuthenticatedTaskSession()
    {
        using var factory = new CustomWebApplicationFactory(services =>
        {
            // 确认 POST 本身触发派发，不能靠下一轮后台扫描碰巧取绿。
            foreach (var worker in services.Where(s => s.ServiceType == typeof(IHostedService)
                         && s.ImplementationType == typeof(TaskDispatcher)).ToArray()) services.Remove(worker);
        });
        factory.UseLoopbackHttp();
        using var client = factory.CreateClient();
        JwtHelper.SetBearerToken(client);
        factory.RegisterWorkspaceTestAdmin();
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<PlatformDbContext>();
        await WorkspaceTaskSchemaBootstrapper.EnsureCreatedAsync(db);
        var sessions = services.GetRequiredService<ISessionRepository>();
        Assert.HasCount(1, services.GetServices<IHostedService>().OfType<TaskCrewReclaimer>().ToArray());
        const string url = "/api/workspaces/default/tasks";
        using var backlog = await client.PostAsJsonAsync(url, new { title = "待办" });
        Assert.AreEqual(HttpStatusCode.Created, backlog.StatusCode);
        Assert.AreEqual("Backlog", (await backlog.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());
        Assert.IsFalse(await db.TaskAssignmentAttempts.AnyAsync());

        using var response = await client.PostAsJsonAsync(url + "/launch", new
        {
            title = "需求细化", workItemKind = "requirement", ownerUserId = "spoof", writeScopes = new[] { "src" }
        });
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var taskId = body.GetProperty("task").GetProperty("taskId").GetString()!;
        var id = body.GetProperty("agentId").GetString()!;
        var session = body.GetProperty("sessionId").GetString()!;
        var key = new ScopedSessionKey("default", "admin", SessionScope.TaskBound, id, taskId);
        Assert.AreEqual(key.TaskSessionId(), session);
        Assert.AreEqual("admin", (await sessions.GetAsync(session))!.OwnerUserId);
        Assert.IsNull(await sessions.FindMainAsync("default", "agent", id));
        Assert.AreEqual(3, await db.TaskChecklistItems.CountAsync(item => item.TaskId == taskId));
        using var reopen = await client.PostAsJsonAsync("/api/workspaces/default/sessions/ensure-scoped",
            new { scope = "task", agentId = id, taskId });
        Assert.AreEqual(HttpStatusCode.OK, reopen.StatusCode, await reopen.Content.ReadAsStringAsync());
        Assert.AreEqual(session, (await reopen.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sessionId").GetString());

        var item = await db.TaskDispatchOutbox.SingleAsync(o => o.TaskId == taskId);
        Assert.AreEqual(TaskDispatchOutboxStatuses.Sent, item.Status);
        Assert.AreEqual(body.GetProperty("assignmentId").GetString(), item.AssignmentId);
        var delivery = (await services.GetRequiredService<IMessageInbox>().ListAsync(new()
        {
            Endpoint = new() { Kind = MessageEndpointKinds.Agent, Id = id, WorkspaceId = "default" },
            WorkspaceId = "default", IncludeDelivered = true
        })).Single();
        await services.GetRequiredService<MessageDeliveryDispatcher>().HandleAsync(new InternalEvent
        {
            Type = "message.deliver", WorkspaceId = "default", AgentId = id,
            Payload = new MessageDeliverEventPayload
            {
                WorkspaceId = "default", RoomId = "default", MessageId = delivery.MessageId,
                DeliveryId = delivery.DeliveryId, From = delivery.From, Target = delivery.Target,
                HandlingMode = delivery.HandlingMode, Content = delivery.Content, Metadata = delivery.Metadata
            }
        });
        var command = await db.ChatExecutionCommands.AsNoTracking().SingleAsync(c => c.AgentInstanceId == id);
        Assert.AreEqual(session, command.SessionId);
        Assert.AreEqual("admin", command.UserId);
    }

    [TestMethod]
    public async Task Launch_FourChildClosuresWakeOnlyTheTaskOwnerViaCommittedOutbox()
    {
        using var factory = new CustomWebApplicationFactory(services =>
        {
            // Keep the isolated SQLite options, including the production post-commit interceptor.
            services.AddSingleton<IDbContextFactory<PlatformDbContext>, PlatformDbContextFactory>();
            foreach (var worker in services.Where(s => s.ServiceType == typeof(IHostedService)
                         && s.ImplementationType == typeof(TaskDispatcher)).ToArray()) services.Remove(worker);
        });
        factory.RegisterWorkspaceTestAdmin();
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<PlatformDbContext>();
        await WorkspaceTaskSchemaBootstrapper.EnsureCreatedAsync(db);
        var launch = await services.GetRequiredService<TaskLaunchService>().LaunchAsync(
            new() { WorkspaceId = "default", Title = "汇总" }, "admin", null, default);
        var store = services.GetRequiredService<SqliteWorkspaceTaskStore>();
        var commands = services.GetRequiredService<TaskCommandService>();
        var children = new List<WorkspaceTask>();
        for (var i = 0; i < 4; i++)
        {
            var child = await store.CreateTaskAsync(new() { WorkspaceId = "default", Title = $"子卡 {i}" });
            children.Add(await store.SetParentTaskIdAsync(child.TaskId, launch.Task.TaskId, child.Version, "admin"));
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var accepted = services.GetRequiredService<ICommittedEventSignal>()
            .WaitForChangeAsync(launch.SessionId, 0, timeout.Token);
        foreach (var child in children)
            await commands.ApplyCommandAsync("default", child.TaskId, TaskCommand.Close, child.Version,
                updatedBy: "admin", reason: "已处理");
        await accepted;
        timeout.Token.ThrowIfCancellationRequested();
        var cmd = await db.ChatExecutionCommands.SingleAsync(c => c.AgentInstanceId == launch.AgentId);
        Assert.AreEqual(launch.SessionId, cmd.SessionId);
        Assert.AreEqual("admin", cmd.UserId);
        StringAssert.StartsWith(cmd.ClientRequestId, "task-wake-");
        var message = await db.ChatMessages.SingleAsync(m => m.MessageId == cmd.UserMessageId);
        foreach (var child in children) StringAssert.Contains(message.Content, child.TaskId);
    }

    [TestMethod]
    public async Task TaskCrewReclaimer_ReopenAfterFailedCommandHasNoStreamingTurn()
    {
        using var factory = new CustomWebApplicationFactory(services =>
        {
            foreach (var worker in services.Where(s => s.ServiceType == typeof(IHostedService) &&
                (s.ImplementationType == typeof(TaskCrewReclaimer) ||
                 s.ImplementationType == typeof(ConversationProjectionWorker))).ToArray()) services.Remove(worker);
        });
        factory.UseLoopbackHttp();
        using var client = factory.CreateClient();
        JwtHelper.SetBearerToken(client);
        factory.RegisterWorkspaceTestAdmin();
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<PlatformDbContext>();
        await WorkspaceTaskSchemaBootstrapper.EnsureCreatedAsync(db);
        var launch = await services.GetRequiredService<TaskLaunchService>().LaunchAsync(
            new() { WorkspaceId = "default", Title = "中断后重开" }, "admin", null, default);
        var session = launch.SessionId;
        db.ChatExecutionCommands.Add(new() { WorkspaceId = "default", SessionId = session, AgentInstanceId = launch.AgentId,
            CommandId = "lost", TurnId = "interrupted", MessageId = "answer", Status = "failed" });
        await db.SaveChangesAsync();
        await services.GetRequiredService<IConversationEventStore>().AppendAsync(session, -1,
            [new(Guid.NewGuid().ToString("N"), "turn.started", 1, "default", "interrupted", "lost", "run",
                "answer", session, "interrupted", null, JsonSerializer.SerializeToElement(new { }))],
            EventWriteCondition.ForRun("run", 1), default);
        Assert.IsNull((await services.GetRequiredService<ConversationProjector>().ProjectAsync(session)).Error);
        async Task<bool> IsStreamingAsync()
        {
            using var response = await client.PostAsJsonAsync("/api/workspaces/default/sessions/ensure-scoped",
                new { scope = "task", agentId = launch.AgentId, taskId = launch.Task.TaskId });
            response.EnsureSuccessStatusCode();
            var snapshot = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("snapshot");
            return snapshot.TryGetProperty("activeTurn", out var active) && active.ValueKind != JsonValueKind.Null;
        }
        Assert.IsTrue(await IsStreamingAsync());
        using var worker = ActivatorUtilities.CreateInstance<TaskCrewReclaimer>(services);
        await worker.ProcessOnceAsync(default);
        await worker.ProcessOnceAsync(default);
        Assert.IsFalse(await IsStreamingAsync());
        Assert.AreEqual(1, await db.ConversationEvents.CountAsync(e => e.ConversationId == session &&
            e.TurnId == "interrupted" && e.Type == "turn.failed"));
    }

    [TestMethod]
    public async Task Launch_CancelDeniesWritesBeforeRecovery_AndRetainsReadOnlySession()
    {
        using var factory = new CustomWebApplicationFactory(services =>
        {
            foreach (var worker in services.Where(s => s.ServiceType == typeof(IHostedService)
                         && s.ImplementationType == typeof(TaskCrewReclaimer)).ToArray()) services.Remove(worker);
        });
        factory.RegisterWorkspaceTestAdmin();
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await WorkspaceTaskSchemaBootstrapper.EnsureCreatedAsync(services.GetRequiredService<PlatformDbContext>());
        var receipt = await services.GetRequiredService<TaskLaunchService>().LaunchAsync(
            new() { WorkspaceId = "default", Title = "取消" }, "admin", null, default);
        var commands = services.GetRequiredService<TaskCommandService>();
        var id = receipt.Task.TaskId;
        var stopped = await commands.StopAsync("default", id, receipt.Task.Version, "admin", default);
        await commands.ApplyCommandAsync("default", id, TaskCommand.Cancel, stopped.Version, updatedBy: "admin");
        var key = new ScopedSessionKey("default", "admin", SessionScope.TaskBound, receipt.AgentId, id);
        var chats = services.GetRequiredService<IScopedChatSessionService>();
        var grants = Assert.IsInstanceOfType<PuddingPlatform.Services.AgentChat.ScopedChatGrants>(
            services.GetRequiredService<IScopedChatGrants>());
        Assert.AreEqual(ChatGrant.Read, await grants.GetAsync("default", "admin", id, default));
        Assert.IsFalse(await chats.CanAccessAsync(key, receipt.SessionId, ChatOperation.Submit));
        using var worker = ActivatorUtilities.CreateInstance<TaskCrewReclaimer>(services);
        await worker.ProcessOnceAsync(default);
        var manifest = await services.GetRequiredService<ITaskCrewAgentService>()
            .ReadCallerAsync("default", receipt.AgentId, default);
        Assert.IsTrue(manifest is { IsFrozen: true, ReclaimedAtUtc: not null, IsEnabled: false });
        Assert.IsTrue((await chats.EnsureSessionAsync(key, receipt.SessionId))!.ReadOnly);
    }
}
