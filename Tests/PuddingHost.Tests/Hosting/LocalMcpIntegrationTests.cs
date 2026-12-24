using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingCode.Abstractions;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Tasks;
using PuddingHost.Hosting;
using PuddingMcpHub;
using PuddingMemoryEngine.Data;
using PuddingMemoryEngine.Entities;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Dtos;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingPlatform.Services.MessageFabric;
using PuddingPlatform.Services.MessageGateway;
using PuddingRuntime.Services.Messaging;

namespace PuddingHost.Tests.Hosting;

[Collection("Pudding application host composition")]
public sealed class LocalMcpIntegrationTests
{
    [Fact]
    public async Task ExternalClient_ThroughFabricAndCommittedTerminal_WakesAndReplaysOnce()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            // Ephemeral port for the test host; the product default is a fixed port.
            Directory.CreateDirectory(Path.Combine(root, "config"));
            await File.WriteAllTextAsync(Path.Combine(root, "config", "system.json"),
                """{"Pudding":{"LocalMcp":{"Port":0}}}""");
            var options = new PuddingHostOptions { Mode = PuddingHostMode.Console, DataRoot = root,
                Urls = ["http://127.0.0.1:0"] };
            var builder = PuddingApplicationHost.CreateBuilder([], options);
            var agent = new TestAgent();
            builder.Services.AddSingleton<IWorkspaceAgentCatalog>(agent);
            builder.Services.AddSingleton<ILocalHubContact>(agent);
            builder.Services.AddSingleton<IAgentRuntimeProfileResolver>(agent);
            builder.Services.AddSingleton<ISubmitTurnHandler>(agent);
            await using var app = PuddingApplicationHost.Build(builder);
            var services = app.Services;
            await using var scope = services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.Teams.Add(new() { Id = 73, Name = "test", TeamId = "test" });
            db.AppUsers.Add(new() { UserId = "test-owner", UserType = UserType.Admin });
            db.Workspaces.Add(new() { WorkspaceId = "test-ws", Name = "Test", Slug = "test", TeamEntityId = 73 });
            await db.SaveChangesAsync();

            var address = services.GetRequiredService<ILocalHubAddress>();
            var listener = Assert.IsAssignableFrom<IHostedService>(address);
            await listener.StartAsync(default);
            Assert.Equal("127.0.0.1", address.BaseAddress!.Host);
            var store = services.GetRequiredService<ExternalAgentBindingStore>();
            var context = new DefaultHttpContext { User = new(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, "test-owner")], "test")) };
            var admin = new ExternalAgentBindingsController(db, store, address)
                { ControllerContext = new() { HttpContext = context } };
            context.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.7");
            Assert.IsType<ForbidResult>(await admin.Create("test-ws", new(), default));
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            var issued = JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(
                await admin.Create("test-ws", new(), default)).Value, JsonSerializerOptions.Web);
            var token = issued.GetProperty("tokenOnce").GetString()!;
            var id = issued.GetProperty("binding").GetProperty("agentId").GetString()!;
            Assert.DoesNotContain(token, JsonSerializer.Serialize(Assert.IsType<OkObjectResult>(
                await admin.Connection("test-ws", id, default)).Value));

            using var client = new HttpClient { BaseAddress = address.BaseAddress, Timeout = TimeSpan.FromSeconds(20) };
            client.DefaultRequestHeaders.Authorization = new("Bearer", token);
            var queued = new TaskCompletionSource<InternalEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var subscription = await services.GetRequiredService<IInternalEventBus>()
                .SubscribeAsync("message.deliver", evt => { queued.TrySetResult(evt); return Task.CompletedTask; });
            var args = new { to = "peer", text = "hello", operationId = "roundtrip", timeoutSeconds = 12 };
            const string path = "api/local-hub/v1/tools/hub_send_and_wait";
            var call = client.PostAsJsonAsync(path, args);
            var first = await Task.WhenAny(queued.Task, call).WaitAsync(TimeSpan.FromSeconds(10));
            if (first == call) Assert.Fail("Premature tool result: " + await (await call).Content.ReadAsStringAsync());
            await services.GetRequiredService<MessageDeliveryDispatcher>().HandleAsync(await queued.Task);
            var turn = Assert.Single(agent.Requests);
            Assert.True(turn.IsTrustedMessageFabricIngress);
            Assert.NotEqual("test-owner", turn.UserId);
            Assert.False(call.IsCompleted);
            Assert.Equal(id, turn.Metadata![MessageFabricTurnMetadata.FromId]);

            // Deterministic model substitute. Commit the real dispatcher's metadata and a matching terminal.
            db.ChatExecutionCommands.Add(new()
            {
                CommandId = "command", BatchId = "batch", WorkspaceId = turn.WorkspaceId, SessionId = turn.ConversationId,
                MessageId = "assistant", UserMessageId = turn.ClientMessageId, TurnId = "turn", AgentInstanceId = "peer",
                Status = "succeeded", TerminalSequence = 2, CreatedAt = 1, CompletedAt = 2,
                MetadataJson = JsonSerializer.Serialize(turn.Metadata)
            });
            db.ConversationEvents.Add(new()
            {
                ConversationId = turn.ConversationId, Sequence = 2, EventId = "event", WorkspaceId = turn.WorkspaceId,
                TurnId = "turn", CommandId = "command", RunId = "run", MessageId = "assistant",
                Type = ConversationEventTypes.TurnCompleted, Payload = """{"kind":"Completed","reply":"received!"}""",
                OccurredAt = "2026-12-24T00:00:00Z", CommittedAt = "2026-12-24T00:00:00Z"
            });
            await db.SaveChangesAsync();
            var projector = new ConversationReplyProjectionWorker(services.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<ConversationReplyProjectionWorker>.Instance);
            Assert.Equal(1, await projector.ProjectBatchAsync());
            Assert.Contains("received!", await (await call.WaitAsync(TimeSpan.FromSeconds(3))).Content.ReadAsStringAsync());
            Assert.Equal(0, await projector.ProjectBatchAsync());
            Assert.Contains("received!", await (await client.PostAsJsonAsync(path, args)).Content.ReadAsStringAsync());
            Assert.Contains("OperationConflict", await (await client.PostAsJsonAsync(path,
                args with { text = "changed" })).Content.ReadAsStringAsync());
            Assert.Single(await db.RoomMessages.ToListAsync());
            var activity = await db.RuntimeActivities.Where(a => a.Component == "studio.hub").ToListAsync();
            Assert.NotEmpty(activity);
            Assert.DoesNotContain(token, JsonSerializer.Serialize(activity));
            store.Update("test-ws", "test-owner", id, new(AllowedHubPermissions:
                [.. PuddingMcpServer.Contracts.McpPermissionGroups.All]));
            await CheckBoardAsync(client, db);
            await CheckMemoryAsync(scope.ServiceProvider, client, id);
            await CheckAuthorsAsync(scope.ServiceProvider, db, admin, context, store, id);
            await listener.StopAsync(default);
        }
        finally
        {
            Serilog.Log.CloseAndFlush();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }

    private static async Task CheckAuthorsAsync(IServiceProvider services, PlatformDbContext db,
        ExternalAgentBindingsController admin, DefaultHttpContext context, ExternalAgentBindingStore store, string id)
    {
        const string ws = "test-ws", owner = "test-owner";
        var taskId = await db.TaskComments.Where(c => c.AuthorId == id).Select(c => c.TaskId).FirstAsync();
        var user = await db.AppUsers.SingleAsync(u => u.UserId == owner);
        user.Username = "Admin";
        user.DisplayName = "小林";
        user.Avatar = "/user-avatars/test.png";
        user.PasswordHash = "never-share-this";
        db.TaskComments.AddRange(
            new() { CommentId = "user-post", TaskId = taskId, WorkspaceId = ws, AuthorKind = TaskCommentAuthorKind.User,
                AuthorId = owner, Content = "hello", CreatedAtUtc = DateTimeOffset.UtcNow },
            new() { CommentId = "unknown-post", TaskId = taskId, WorkspaceId = ws, AuthorKind = TaskCommentAuthorKind.Agent,
                AuthorId = "mcp.unknown", Content = "unknown", CreatedAtUtc = DateTimeOffset.UtcNow });
        db.TaskMcpAuthors.Add(new() { WorkspaceId = "other", AgentId = "mcp.unknown", DisplayName = "foreign" });
        await db.SaveChangesAsync();
        var controller = ActivatorUtilities.CreateInstance<TaskController>(services);
        controller.ControllerContext = new() { HttpContext = context };
        async Task<IReadOnlyList<TaskPost>> Read()
        {
            var result = await controller.Discussion(ws, taskId, null, default);
            return Assert.IsType<TaskPostPage>(Assert.IsType<OkObjectResult>(result.Result).Value).Items;
        }
        async Task<TaskPostAuthor> Client() => (await Read()).First(p => p.AuthorId == id).Author!;

        store.Update(ws, owner, id, new(DisplayName: "客户端甲"));
        var reset = store.Reset(ws, owner, id);
        var posts = await Read();
        var person = posts.Single(p => p.AuthorKind == "user").Author!;
        Assert.Equal("小林", person.DisplayName);
        Assert.Equal(user.Avatar, person.AvatarUrl);
        Assert.Equal("管理员", person.Role);
        Assert.Null(posts.Single(p => p.AuthorId == "mcp.unknown").Author!.DisplayName);
        var client = posts.First(p => p.AuthorId == id);
        Assert.Equal("mcp", client.AuthorKind);
        Assert.Equal("客户端甲", client.Author!.DisplayName);
        Assert.Contains("hub.task.read", client.Author.Capabilities!);
        var payload = JsonSerializer.Serialize(posts);
        Assert.DoesNotContain(reset.TokenOnce, payload);
        Assert.DoesNotContain("never-share-this", payload);
        Assert.DoesNotContain("TokenActive", payload);
        context.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.7");
        Assert.Null((await Client()).Capabilities);
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        store.Revoke(ws, owner, id);
        Assert.Equal("disabled", (await Client()).Status);
        Assert.IsType<NoContentResult>(await admin.Delete(ws, id, default));
        var removed = await Client();
        Assert.Equal("deleted", removed.Status);
        Assert.Equal("客户端甲", removed.DisplayName);
        Assert.Null(removed.Capabilities);
    }

    private static async Task CheckMemoryAsync(IServiceProvider services, HttpClient client, string id)
    {
        await using var db = await services.GetRequiredService<IDbContextFactory<MemoryLibraryDbContext>>()
            .CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();
        foreach (var (ws, owner, name) in new[] { ("test-ws", id, "own"), ("test-ws", "peer", "peer-private"),
                     ("other", id, "outside"), ("test-ws", (string?)null, "shared") })
        {
            var library = new LibraryEntity { WorkspaceId = ws, AgentId = owner, Name = name };
            var book = new BookEntity { LibraryId = library.LibraryId, Title = name };
            db.Libraries.Add(library);
            db.Books.Add(book);
            db.Chapters.Add(new() { BookId = book.BookId, Title = name, Content = "example " + name });
        }
        await db.SaveChangesAsync();
        var result = await client.PostAsJsonAsync("api/local-hub/v1/tools/hub_memory_search", new { query = "example" });
        var body = await result.Content.ReadAsStringAsync();
        Assert.Contains("example own", body);
        Assert.Contains("example shared", body);
        Assert.DoesNotContain("peer-private", body);
        Assert.DoesNotContain("outside", body);
    }

    private static async Task CheckBoardAsync(HttpClient client, PlatformDbContext db)
    {
        async Task ExpectError(string name, object args, string error)
        {
            using var response = await client.PostAsJsonAsync("api/local-hub/v1/tools/hub_" + name, args);
            var value = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.True(value.GetProperty("isError").GetBoolean());
            Assert.Equal(error, value.GetProperty("content")[0].GetProperty("text").GetString());
        }
        async Task<JsonElement> Tool(string name, object args)
        {
            using var response = await client.PostAsJsonAsync("api/local-hub/v1/tools/hub_" + name, args);
            var value = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.True(response.IsSuccessStatusCode, name + " " + value);
            var text = value.GetProperty("content")[0].GetProperty("text").GetString()!;
            Assert.False(value.GetProperty("isError").GetBoolean(), name + " " + text);
            return JsonSerializer.Deserialize<JsonElement>(text);
        }
        var created = await Tool("task_create", new { title = "S2 test", type = "task", priority = "p2", assigneeAgentId = "peer" });
        var taskId = created.GetProperty("taskId").GetString()!;
        var patch = new { priority = "p1", tags = new[] { "mcp" }, status = "Ready" };
        var updated = await Tool("task_update", new { taskId, patch });
        Assert.Equal("p1", updated.GetProperty("priority").GetString());
        Assert.Single((await Tool("task_list", new { status = "Ready" })).EnumerateArray());
        var comment = new { taskId, operationId = "comment1", text = "hello board" };
        await Tool("task_comment", comment);
        await Tool("task_comment", comment);
        var handoff = new { schema = "pudding.handoff/1", status = "completed", summary = "done",
            artifacts = Array.Empty<object>(), verification = Array.Empty<object>(), blockers = Array.Empty<object>(), next = (object?)null };
        await Tool("submit_handoff", new { taskId, handoff });
        Assert.Equal(2, (await Tool("task_get", new { taskId })).GetProperty("comments").GetArrayLength());
        var prefix = taskId[..8];
        db.WorkspaceTasks.Add(new() { WorkspaceId = "other", TaskId = prefix + new string('1', 24), Title = "private" });
        await db.SaveChangesAsync();
        foreach (var shortId in new[] { prefix, "#" + prefix.ToUpperInvariant(), taskId[..19] })
        {
            var found = await Tool("task_get", new { taskId = shortId });
            Assert.Equal(taskId, found.GetProperty("task").GetProperty("taskId").GetString());
            Assert.Equal(2, found.GetProperty("comments").GetArrayLength());
        }
        await ExpectError("task_get", new { taskId = prefix[..7] }, "InvalidTaskId");
        await ExpectError("task_get", new { taskId = prefix + "%" }, "InvalidTaskId");
        await ExpectError("task_get", new { taskId = prefix + new string('1', 23) }, "TaskNotFound");
        await ExpectError("task_comment", comment with { taskId = prefix }, "TaskNotFound");
        db.WorkspaceTasks.Add(new() { WorkspaceId = "test-ws", TaskId = prefix + new string('2', 24), Title = "ambiguous" });
        await db.SaveChangesAsync();
        await ExpectError("task_get", new { taskId = prefix }, "AmbiguousTaskId");
        Assert.Equal(2, (await Tool("task_get", new { taskId })).GetProperty("comments").GetArrayLength());
        Assert.Equal("Reserved", (await Tool("task_launch", new { taskId })).GetProperty("status").GetString());
        var second = await Tool("task_create", new { title = "second" });
        var otherId = second.GetProperty("taskId").GetString()!;
        await Tool("task_update", new { taskId = otherId, patch });
        Assert.Equal("Reserved", (await Tool("task_assign", new { taskId = otherId, assigneeAgentId = "peer" }))
            .GetProperty("status").GetString());
    }

    private sealed class TestAgent : IWorkspaceAgentCatalog, ILocalHubContact, IAgentRuntimeProfileResolver,
        ISubmitTurnHandler
    {
        public List<SubmitTurnCommand> Requests { get; } = [];
        public Task<IReadOnlyList<WorkspaceAgentDto>> ListAgentsAsync(string workspaceId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<WorkspaceAgentDto>>([new("peer", "Peer", null, "Peer", null, null,
                null, "main-test", null, null, null, true, false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)]);
        public Task<string?> DriverAsync(string workspace, string actor, string agent, CancellationToken ct) =>
            Task.FromResult<string?>(agent == "peer" ? "api" : null);
        public Task<AgentRuntimeProfile> ResolveAsync(string workspaceId, string agentId, CancellationToken ct = default) =>
            Task.FromResult(new AgentRuntimeProfile { WorkspaceId = workspaceId, AgentId = agentId,
                MainSessionId = "main-test", DisplayName = "Peer" });
        public Task<AcceptanceResult> HandleAsync(SubmitTurnCommand command, CancellationToken ct)
        {
            Requests.Add(command);
            return Task.FromResult(new AcceptanceResult { ConversationId = command.ConversationId,
                MessageId = command.ClientMessageId, TurnIds = ["turn"], CommandIds = ["command"], AcceptedSequence = 1 });
        }
    }
}
