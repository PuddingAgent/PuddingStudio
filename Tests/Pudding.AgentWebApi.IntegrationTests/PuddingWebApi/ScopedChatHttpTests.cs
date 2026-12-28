using System.Net;
using Microsoft.AspNetCore.Hosting;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PuddingChatScope;
using PuddingCode.Configuration;
using PuddingCode.Platform;
using PuddingController.Services;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Tasks;

namespace PuddingWebApiTests;

[TestClass, DoNotParallelize, TestCategory("Component.PuddingWebApi")]
public sealed class ScopedChatHttpTests
{
    private readonly ChatStreamProbe _streams = new();
    private const string Agent = "scoped-test";
    private const string Card = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string OtherCard = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string EnsureUrl = "/api/workspaces/default/sessions/ensure-scoped";
    private CustomWebApplicationFactory _factory = null!;
    private HttpClient _client = null!;
    private PuddingDataPaths _paths = null!;
    private IDbContextFactory<PlatformDbContext> _db = null!;
    private ISessionRepository _sessions = null!;

    [TestInitialize]
    public async Task Start()
    {
        _factory = new CustomWebApplicationFactory(services =>
            services.AddSingleton<IStartupFilter>(_streams));
        _factory.UseLoopbackHttp();
        _client = _factory.CreateClient();
        JwtHelper.SetBearerToken(_client);
        _factory.RegisterWorkspaceTestAdmin();
        _paths = _factory.Services.GetRequiredService<PuddingDataPaths>();
        _db = _factory.Services.GetRequiredService<IDbContextFactory<PlatformDbContext>>();
        _sessions = _factory.Services.GetRequiredService<ISessionRepository>();
        await using var db = await _db.CreateDbContextAsync();
        await WorkspaceTaskSchemaBootstrapper.EnsureCreatedAsync(db);
        db.WorkspaceTasks.Add(new WorkspaceTaskEntity { WorkspaceId = "default", TaskId = Card, Title = "chat" });
        await db.SaveChangesAsync();
        await AtomicFileWriter.WriteJsonAsync(_paths.WorkspaceAgentRefFile("default", Agent),
            new WorkspaceAgentRef { WorkspaceId = "default", AgentInstanceId = Agent, IsEnabled = true },
            JsonSerializerOptions.Web);
        await SeedAgent();
    }

    [TestCleanup]
    public void Stop()
    {
        _client?.Dispose();
        _factory?.Dispose();
    }

    private Task SeedAgent(bool temporary = false, bool reclaimed = false) =>
        AtomicFileWriter.WriteJsonAsync(Path.Combine(_paths.AgentInstanceRoot(Agent), "manifest.json"),
            new AgentInstanceManifest
            {
                WorkspaceId = "default", AgentInstanceId = Agent, TemplateId = "general-assistant",
                MainSessionId = temporary ? null : "main-before",
                Lifecycle = temporary ? "TaskBound" : null, BoundTaskId = temporary ? Card : null,
                ReclaimedAtUtc = reclaimed ? DateTimeOffset.UtcNow : null,
            }, JsonSerializerOptions.Web);

    private async Task<string> EnsureAsync(bool readOnly = false)
    {
        using var response = await _client.PostAsJsonAsync(EnsureUrl,
            new { scope = "task", agentId = Agent, taskId = Card, ownerUserId = "spoof", readOnly = false });
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual("TaskBound", body.GetProperty("scope").GetString());
        Assert.AreEqual(readOnly, body.GetProperty("readOnly").GetBoolean());
        Assert.AreEqual(JsonValueKind.Object, body.GetProperty("snapshot").ValueKind);
        var id = body.GetProperty("sessionId").GetString()!;
        Assert.AreEqual(id, body.GetProperty("conversationId").GetString());
        return id;
    }

    [TestMethod]
    public async Task IndependentIndexes_ReadOneWinnerAndRejectPromotion()
    {
        // Separate empty indexes exercise the file-level race, not just the singleton semaphore.
        var key = new ScopedSessionKey("default", "admin", SessionScope.TaskBound, Agent, Card);
        var repos = Enumerable.Range(0, 20).Select(_ => new InMemorySessionRepository(_paths)).ToArray();
        var candidates = repos.Select((_, index) => new SessionRecord
        {
            WorkspaceId = key.WorkspaceId, OwnerUserId = key.OwnerUserId, SessionId = key.TaskSessionId(),
            AgentInstanceId = Agent, AgentTemplateId = "general-assistant", PrincipalKind = "task-chat",
            PrincipalId = Card, ChannelId = "task-chat", SessionType = SessionType.TaskSession, Title = $"writer-{index}",
        }).ToArray();
        var winners = await Task.WhenAll(repos.Select((r, index) => r.EnsureTaskChatAsync(candidates[index])));
        Assert.HasCount(1, winners.Distinct().ToArray());
        var winner = winners[0];
        Assert.AreEqual(winner, await new InMemorySessionRepository(_paths).GetAsync(key.TaskSessionId()));
        await Assert.ThrowsAsync<InvalidDataException>(() => repos[0].EnsureTaskChatAsync(winner with { PrincipalId = "wrong" }));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => repos[0].RebindMainAsync("default", "agent", Agent, winner.SessionId));
        Assert.IsNull(await repos[0].FindMainAsync("default", "agent", Agent));
    }

    [TestMethod]
    public async Task ConcurrentEnsure_RestartAndCommentIsolation()
    {
        var discussion = new TaskDiscussionService(_db);
        for (int i = 1; i <= 10; i++)
        {
            const string comments = $"/api/workspaces/default/tasks/{Card}/comments";
            using var write = await _client.PostAsJsonAsync(comments, new { content = $"comment {i}" });
            Assert.AreEqual(HttpStatusCode.OK, write.StatusCode, await write.Content.ReadAsStringAsync());
            var read = await _client.GetFromJsonAsync<JsonElement[]>(comments);
            Assert.HasCount(i, read!);
        }
        Assert.IsFalse((await _sessions.QueryAsync()).Any(s => s.PrincipalKind == "task-chat"));
        var ids = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => EnsureAsync()));
        Assert.HasCount(1, ids.Distinct().ToArray());
        var persisted = (await _sessions.QueryAsync()).Single(s => s.PrincipalKind == "task-chat");
        Assert.AreEqual(ids[0], persisted.SessionId);
        Assert.AreEqual("admin", persisted.OwnerUserId);
        Assert.AreEqual(Card, persisted.PrincipalId);
        var restarted = new InMemorySessionRepository(_paths);
        Assert.AreEqual(persisted, (await restarted.QueryAsync()).Single(s => s.PrincipalKind == "task-chat"));
        var service = new PuddingPlatform.Services.AgentChat.ScopedChatSessionService(restarted,
            _factory.Services.GetRequiredService<PuddingPlatform.Services.AgentChat.AgentMainSessionResolver>(),
            _factory.Services.GetRequiredService<PuddingPlatform.Services.IWorkspaceAgentCatalog>(),
            _factory.Services.GetRequiredService<IScopedChatGrants>());
        var reopened = await service.EnsureSessionAsync(new("default", "admin", SessionScope.TaskBound, Agent, Card));
        Assert.AreEqual(ids[0], reopened!.SessionId);
        Assert.IsNull(await _sessions.FindMainAsync("default", "agent", Agent));
        var manifest = await File.ReadAllTextAsync(Path.Combine(_paths.AgentInstanceRoot(Agent), "manifest.json"));
        Assert.AreEqual("main-before", JsonSerializer.Deserialize<AgentInstanceManifest>(manifest, JsonSerializerOptions.Web)!.MainSessionId);
        Assert.HasCount(10, (await discussion.ReadAsync("default", Card, null, default)).Items);
        using var scope = _factory.Services.CreateScope();
        var turns = scope.ServiceProvider.GetRequiredService<PuddingPlatform.Services.AgentChat.ScopedChatTurnReader>();
        var turn = await turns.ReadAsync(ids[0], "default", "admin", Agent, true, default);
        Assert.AreEqual(Card, JsonSerializer.Deserialize<JsonElement>(turn.Summary).GetProperty("taskId").GetString());
        Assert.DoesNotContain("comment", turn.Summary);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            turns.ReadAsync(ids[0], "default", "another", Agent, true, default));
        Assert.AreEqual(HttpStatusCode.NotFound, (await _client.GetAsync($"/api/session/{ids[0]}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await _client.DeleteAsync($"/api/session/{ids[0]}")).StatusCode);
        Assert.IsNotNull(await _sessions.GetAsync(ids[0]));

    }

    [TestMethod]
    public async Task OpenHistorySubmitAndSubscribe_DenyAllSixteenMismatches()
    {
        var id = await EnsureAsync();
        Assert.AreEqual(HttpStatusCode.OK, (await _client.GetAsync($"/api/conversations/{id}/history")).StatusCode);
        await using (var otherDb = await _db.CreateDbContextAsync())
        {
            otherDb.AppUsers.Add(new() { UserId = "other", Username = "other", Email = "other@example.test",
                TokenVersion = JwtHelper.TestVersion });
            await otherDb.SaveChangesAsync();
        }
        foreach (var mismatch in new[] { "workspace", "owner", "id", "revoked" })
        {
            using var client = _factory.CreateClient();
            var user = mismatch == "owner" ? "other" : "admin";
            client.DefaultRequestHeaders.Authorization = new("Bearer", JwtHelper.GenerateToken(user, user, user == "admin" ? "admin" : "user"));
            var workspace = mismatch == "workspace" ? "elsewhere" : "default";
            client.DefaultRequestHeaders.Add("X-Workspace-Id", workspace);
            var target = mismatch == "id" ? id + "0" : id;
            if (mismatch == "revoked")
            {
                await using var db = await _db.CreateDbContextAsync();
                await db.WorkspaceTasks.Where(t => t.TaskId == Card).ExecuteUpdateAsync(
                    set => set.SetProperty(t => t.WorkspaceId, "other"));
            }

            // Workspace denial runs first. A revoked task binding stays hidden within an authorized workspace.
            var expected = mismatch == "revoked" ? HttpStatusCode.NotFound : HttpStatusCode.Forbidden;
            using var open = await client.PostAsJsonAsync($"/api/workspaces/{workspace}/sessions/ensure-scoped",
                new { scope = "TaskBound", taskId = Card, agentId = Agent, sessionId = target });
            Assert.AreEqual(expected, open.StatusCode, $"open {mismatch}");
            using var history = await client.GetAsync($"/api/conversations/{target}/history");
            Assert.AreEqual(expected, history.StatusCode, $"history {mismatch}");
            using var submit = await Submit(client, target);
            Assert.AreEqual(expected, submit.StatusCode, $"submit {mismatch}");
            using var subscribe = await client.GetAsync($"/api/sessions/{target}/events/stream?afterSequence=0",
                HttpCompletionOption.ResponseHeadersRead);
            Assert.AreEqual(expected, subscribe.StatusCode, $"subscribe {mismatch}");
        }
    }

    [TestMethod]
    public async Task Reclaimed_ReadExistingHistoryOnly_RejectAllCommands()
    {
        await SeedAgent(temporary: true);
        var id = await EnsureAsync();
        _client.DefaultRequestHeaders.Add("X-Workspace-Id", "default");
        Assert.AreEqual(HttpStatusCode.NotFound, (await Submit(_client, "arbitrary-unscoped")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await _client.PostAsJsonAsync(EnsureUrl,
            new { scope = "resident", agentId = Agent })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Accepted, (await Submit(_client, id)).StatusCode);
        await SeedAgent(temporary: true, reclaimed: true);
        Assert.AreEqual(id, await EnsureAsync(readOnly: true));
        Assert.AreEqual(HttpStatusCode.OK, (await _client.GetAsync($"/api/conversations/{id}/history")).StatusCode);
        var turns = $"/api/v1/conversations/{id}/turns/one";
        Assert.AreEqual(HttpStatusCode.NotFound, (await Submit(_client, id)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await _client.PostAsJsonAsync($"/api/sessions/{id}/decide",
            new { approvalId = "one", decision = "allow_once" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await _client.PostAsJsonAsync($"{turns}/steering", new { text = "stop" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await _client.PostAsync($"{turns}/cancel", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await _client.GetAsync($"/api/sessions/{id}/events/stream",
            HttpCompletionOption.ResponseHeadersRead)).StatusCode);
    }

    [TestMethod]
    public async Task TwoWindows_ReconnectWithIndependentCursors_RevocationStopsLiveStream()
    {
        var id = await EnsureAsync();
        using var resident = await _client.PostAsJsonAsync(EnsureUrl, new { scope = "resident", agentId = Agent });
        Assert.AreEqual(HttpStatusCode.OK, resident.StatusCode, await resident.Content.ReadAsStringAsync());
        var main = (await resident.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sessionId").GetString()!;
        Assert.AreNotEqual(main, id);
        var store = _factory.Services.GetRequiredService<IConversationEventStore>();
        async Task Add(string target, int sequence)
        {
            var fact = new NewConversationEvent(Guid.NewGuid().ToString("N"),
                ConversationEventTypes.MessageCreated, 1, "default", "turn", null, null, $"msg-{sequence}",
                null, null, null, JsonSerializer.SerializeToElement(new { target, sequence }),
                Agent, ConversationEventSourceKind.Agent);
            await store.AppendAsync(target, -1, [fact], EventWriteCondition.ForRun("test", 0), default);
        }
        for (var i = 1; i <= 100; i++)
        {
            await Add(main, i);
            await Add(id, i);
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        async Task Replay(string target, int after, int through, bool revoke)
        {
            using var response = await _client.GetAsync($"/api/sessions/{target}/events/stream?afterSequence={after}",
                HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, $"SSE {target}");
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
            for (var i = after + 1; i <= through; i++)
            {
                Assert.AreEqual($"id: {i}", await reader.ReadLineAsync(timeout.Token));
                Assert.AreEqual($"event: {ConversationEventTypes.MessageCreated}", await reader.ReadLineAsync(timeout.Token));
                var line = await reader.ReadLineAsync(timeout.Token);
                var frame = JsonSerializer.Deserialize<JsonElement>(line![6..]);
                Assert.IsTrue(frame.GetProperty("replay").GetBoolean());
                Assert.AreEqual(target, frame.GetProperty("conversationId").GetString());
                Assert.AreEqual(i, frame.GetProperty("sequence").GetInt32());
                Assert.AreEqual(target, frame.GetProperty("payload").GetProperty("target").GetString());
                Assert.AreEqual(i, frame.GetProperty("payload").GetProperty("sequence").GetInt32());
                Assert.AreEqual("", await reader.ReadLineAsync(timeout.Token));
            }
            if (!revoke) return;
            await using var db = await _db.CreateDbContextAsync();
            await db.WorkspaceTasks.Where(t => t.TaskId == Card).ExecuteUpdateAsync(
                set => set.SetProperty(t => t.WorkspaceId, "private"));
            await Add(target, through + 1);
            Assert.IsNull(await reader.ReadLineAsync(timeout.Token));
        }

        await Task.WhenAll(Replay(main, 0, 37, false), Replay(id, 0, 57, false));
        await Task.WhenAll(Replay(main, 37, 100, false), Replay(id, 57, 100, true));
        _client.DefaultRequestHeaders.Add("X-Workspace-Id", "default");
        using var reconnect = await _client.GetAsync($"/api/sessions/{id}/events/stream?afterSequence=100",
            HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        Assert.AreEqual(HttpStatusCode.NotFound, reconnect.StatusCode);
        using var submit = await Submit(_client, id);
        Assert.AreEqual(HttpStatusCode.NotFound, submit.StatusCode);
        Assert.AreEqual(main, (await _sessions.FindMainAsync("default", "agent", Agent))!.SessionId);
    }

    [TestMethod]
    public async Task TenTurns_NoImplicitCommentsOrMainSwitch()
    {
        var id = await EnsureAsync();
        _client.DefaultRequestHeaders.Add("X-Workspace-Id", "default");
        string? main = null;
        if (Environment.GetEnvironmentVariable("PUDDING_CHAT_WEB_TEST") == "1")
        {
            await using var seed = await _db.CreateDbContextAsync();
            seed.WorkspaceTasks.Add(new WorkspaceTaskEntity { WorkspaceId = "default", TaskId = OtherCard, Title = "switch" });
            await seed.SaveChangesAsync();
            using var resident = await _client.PostAsJsonAsync(EnsureUrl, new { scope = "resident", agentId = Agent });
            resident.EnsureSuccessStatusCode();
            main = (await resident.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sessionId").GetString()!;
            await _streams.RunFrontendAsync(_client.BaseAddress!, main, id, Card, OtherCard,
                _factory.Services.GetRequiredService<IConversationEventStore>());
        }
        else
        {
            for (int i = 0; i < 10; i++)
            {
                using var response = await Submit(_client, id);
                Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode, await response.Content.ReadAsStringAsync());
            }
        }
        await using var db = await _db.CreateDbContextAsync();
        Assert.AreEqual(10, await db.ChatExecutionCommands.CountAsync(c => c.SessionId == id));
        Assert.IsFalse(await db.TaskComments.AnyAsync(t => t.TaskId == Card || t.TaskId == OtherCard));
        Assert.AreEqual(main, (await _sessions.FindMainAsync("default", "agent", Agent))?.SessionId);
        var tasks = (await _sessions.QueryAsync()).Where(s => s.PrincipalKind == "task-chat").ToArray();
        Assert.HasCount(main == null ? 1 : 2, tasks);
        if (main != null)
        {
            var other = tasks.Single(s => s.PrincipalId == OtherCard).SessionId;
            Assert.AreEqual(other, _streams.SwitchedSession);
            Assert.IsFalse(await db.ChatExecutionCommands.AnyAsync(c => c.SessionId == main || c.SessionId == other));
        }
    }

    private static Task<HttpResponseMessage> Submit(HttpClient client, string id) =>
        client.PostAsJsonAsync($"/api/v1/conversations/{id}/turns", new
        {
            clientRequestId = Guid.NewGuid().ToString("N"), clientMessageId = Guid.NewGuid().ToString("N"),
            recipients = new { type = "agent", agentIds = new[] { Agent } },
            content = new[] { new { type = "text", text = "hello" } },
        });
}
