using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PuddingCode.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingPlatform.Services.MessageFabric;
using PuddingPlatform.Services.Tasks;

namespace PuddingWebApiTests;

[TestClass, DoNotParallelize, TestCategory("Component.PuddingWebApi")]
public sealed class WorkspaceMainSessionTests
{
    private const string Workspace = "ws-reports";
    private const string Agent = Workspace + ".assistant";
    private const string Root = "/api/workspaces/" + Workspace;
    private const string Open = Root + "/agents/" + Agent + "/conversation-open";
    private const string Main = "/api/sessions/main";
    private readonly CustomWebApplicationFactory _factory = new(services =>
    {
        services.AddSingleton<IAgentRuntimeProfileResolver, WorkspaceReplyFixture>();
        services.AddSingleton<ITurnExecutor, WorkspaceReplyFixture>();
    });
    private IDbContextFactory<PlatformDbContext> _db = null!;
    private ISessionRepository _sessions = null!;
    private string _manifest = null!;

    // Use real acceptance, execution leases, event storage and projection. No external provider or credentials.
    private sealed class WorkspaceReplyFixture : IAgentRuntimeProfileResolver, ITurnExecutor
    {
        public Task<AgentRuntimeProfile> ResolveAsync(string workspaceId, string agentId, CancellationToken ct) =>
            Task.FromResult(new AgentRuntimeProfile
            {
                WorkspaceId = workspaceId, AgentId = agentId, DisplayName = "test",
                PreferredProviderId = "test", PreferredModelId = "test"
            });

        public async IAsyncEnumerable<TurnExecutionEvent> ExecuteAsync(TurnExecutionContext context,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            var reply = $"reply-to-{context.UserId}";
            yield return new("chunk", ConversationEventTypes.MessageContentAppended, 1,
                JsonSerializer.SerializeToElement(new { delta = reply }), false, null);
            yield return new("done", ConversationEventTypes.TurnCompleted, 1,
                JsonSerializer.SerializeToElement(new { }), true, TurnTerminalInfo.Success(reply, null));
        }
    }

    [TestInitialize]
    public async Task Setup()
    {
        _factory.UseLoopbackHttp();
        _factory.RegisterWorkspaceTestAdmin();
        _db = _factory.Services.GetRequiredService<IDbContextFactory<PlatformDbContext>>();
        _sessions = _factory.Services.GetRequiredService<ISessionRepository>();
        await using var db = await _db.CreateDbContextAsync();
        var workspace = new WorkspaceEntity
        {
            WorkspaceId = Workspace, Slug = Workspace, Name = "restricted", TeamEntityId = 1,
            TeamAccessPolicy = WorkspaceAccessPolicy.Write, CompanyAccessPolicy = WorkspaceAccessPolicy.None
        };
        db.Workspaces.Add(workspace);
        var other = await db.Workspaces.SingleAsync(w => w.WorkspaceId == "default");
        other.TeamAccessPolicy = WorkspaceAccessPolicy.Write;
        other.CompanyAccessPolicy = WorkspaceAccessPolicy.ReadOnly; // persisted default on older installations
        foreach (var (name, level) in new[]
        {
            ("report-manager", WorkspaceAccessPolicy.Manage), ("writer", WorkspaceAccessPolicy.Write),
            ("reader", WorkspaceAccessPolicy.ReadOnly), ("outsider", WorkspaceAccessPolicy.None)
        })
        {
            var user = new AppUserEntity
            {
                UserId = name, Username = name, Email = name + "@example.test", TokenVersion = JwtHelper.TestVersion, UserType = UserType.SimpleUser
            };
            db.WorkspaceMembers.Add(new WorkspaceMemberEntity
            {
                User = user, Workspace = name == "outsider" ? other : workspace,
                AccessLevel = name == "outsider" ? WorkspaceAccessPolicy.Manage : level
            });
        }
        await db.SaveChangesAsync();
        var paths = _factory.Services.GetRequiredService<PuddingDataPaths>();
        await AtomicFileWriter.WriteJsonAsync(paths.WorkspaceAgentRefFile(Workspace, Agent),
            new WorkspaceAgentRef { WorkspaceId = Workspace, AgentInstanceId = Agent, IsEnabled = true },
            JsonSerializerOptions.Web);
        _manifest = Path.Combine(paths.AgentInstanceRoot(Agent), "manifest.json");
        await AtomicFileWriter.WriteJsonAsync(_manifest, new AgentInstanceManifest
        {
            WorkspaceId = Workspace, AgentInstanceId = Agent, TemplateId = "general-assistant"
        }, JsonSerializerOptions.Web);
    }

    [TestCleanup]
    public void Cleanup() => _factory.Dispose();

    private HttpClient Client(string user)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer",
            JwtHelper.GenerateToken(user, user, user == "admin" ? "admin" : "user"));
        return client;
    }

    private static Task<HttpResponseMessage> Ensure(HttpClient client) => client.PostAsJsonAsync(Main,
        new { workspaceId = Workspace, principalKind = "agent", principalId = Agent, agentTemplateId = "general-assistant" });

    private static async Task<string> OpenMain(HttpClient client)
    {
        using var result = await Ensure(client);
        Assert.AreEqual(HttpStatusCode.OK, result.StatusCode, await result.Content.ReadAsStringAsync());
        return (await result.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sessionId").GetString()!;
    }

    private static async Task<HttpResponseMessage> Send(HttpClient client, string id, string message, string workspace = Workspace)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/conversations/{id}/turns");
        request.Headers.Add("X-Workspace-Id", workspace);
        request.Content = JsonContent.Create(new
        {
            clientRequestId = Guid.NewGuid().ToString("N"), clientMessageId = message,
            recipients = new { type = "agent", agentIds = new[] { Agent } },
            content = new[] { new { type = "text", text = message } }
        });
        return await client.SendAsync(request);
    }

    private static async Task Denied(HttpResponseMessage response, string code = "workspace_access_denied")
    {
        using (response)
        {
            Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode, response.RequestMessage!.RequestUri!.ToString());
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.AreEqual(code, body.GetProperty("code").GetString());
            Assert.DoesNotContain("admin-history", body.GetRawText());
        }
    }

    [TestMethod]
    public async Task NonTeamManager_OnlySeesTheExplicitlyGrantedWorkspace()
    {
        using var manager = Client("report-manager");
        var workspaces = await manager.GetFromJsonAsync<JsonElement[]>("/api/workspaces");
        Assert.AreEqual(Workspace, workspaces!.Single().GetProperty("workspaceId").GetString());
        Assert.AreEqual("Manage", workspaces!.Single().GetProperty("currentUserAccessLevel").GetString());
        await Denied(await manager.GetAsync("/api/workspaces/default"));
        await Denied(await manager.GetAsync("/api/workspaces/default/agents"));
        await Denied(await manager.GetAsync("/api/session/workspace/default"));
        await Denied(await manager.PostAsJsonAsync(Main, new
        {
            workspaceId = "default", principalKind = "agent", principalId = "other", agentTemplateId = "general-assistant"
        }));
        Assert.AreEqual(HttpStatusCode.OK, (await manager.GetAsync(Root + "/agents")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await manager.GetAsync(Root + "/members")).StatusCode);
        using var admin = Client("admin");
        Assert.AreEqual(await OpenMain(admin), await OpenMain(manager));
        Assert.AreEqual(HttpStatusCode.OK, (await manager.GetAsync(Open)).StatusCode);
    }

    [TestMethod]
    [DataRow("report-manager")]
    [DataRow("writer")]
    [DataRow("reader")]
    public async Task TC01_AdminMain_SharedHistoryAndEvents_WriteReceiptBelongsToSender(string actor)
    {
        using var admin = Client("admin");
        var id = await OpenMain(admin);
        using var initial = await Send(admin, id, "admin-history");
        Assert.AreEqual(HttpStatusCode.Accepted, initial.StatusCode, await initial.Content.ReadAsStringAsync());
        using var member = Client(actor);
        Assert.AreEqual(id, await OpenMain(member));
        Assert.AreEqual("admin", (await _sessions.GetAsync(id))!.OwnerUserId);
        using var scoped = await member.PostAsJsonAsync(Root + "/sessions/ensure-scoped", new { scope = "resident", agentId = Agent });
        Assert.AreEqual(HttpStatusCode.OK, scoped.StatusCode);
        var binding = await scoped.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual(id, binding.GetProperty("sessionId").GetString());
        Assert.AreEqual(actor == "reader", binding.GetProperty("readOnly").GetBoolean());
        var snapshot = await member.GetFromJsonAsync<JsonElement>(Open);
        Assert.AreEqual(id, snapshot.GetProperty("conversationId").GetString());
        Assert.AreEqual("admin-history", snapshot.GetProperty("history").GetProperty("items")[0].GetProperty("preview").GetString());
        foreach (var url in new[] { $"/api/conversations/{id}/history", $"/api/sessions/{id}/events" })
            Assert.Contains("admin-history", await member.GetStringAsync(url));
        foreach (var url in new[] { "/api/session/workspace/" + Workspace, "/api/sessions?workspaceId=" + Workspace,
                     Root + "/agents/status", Root + "/agents/" + Agent + "/conversation" })
            Assert.Contains(id, await member.GetStringAsync(url), url);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using (var replay = await member.GetAsync($"/api/sessions/{id}/events/stream?afterSequence=0",
                   HttpCompletionOption.ResponseHeadersRead, timeout.Token))
        {
            Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode);
            using var reader = new StreamReader(await replay.Content.ReadAsStreamAsync(timeout.Token));
            Assert.AreEqual("id: 1", await reader.ReadLineAsync(timeout.Token));
            Assert.AreEqual($"event: {ConversationEventTypes.TurnAccepted}", await reader.ReadLineAsync(timeout.Token));
        }

        using var sent = await Send(member, id, "member-message");
        await using var db = await _db.CreateDbContextAsync();
        if (actor == "reader")
        {
            await Denied(sent, "workspace_write_denied");
            Assert.AreEqual(1, await db.ChatExecutionCommands.CountAsync(c => c.SessionId == id));
            return;
        }
        Assert.AreEqual(HttpStatusCode.Accepted, sent.StatusCode, await sent.Content.ReadAsStringAsync());
        var message = await db.ChatMessages.SingleAsync(m => m.SessionId == id && m.MessageId == "member-message");
        Assert.AreEqual(actor, message.UserId);
        var receipt = _factory.Services.GetRequiredService<ChannelDevelopmentTrust>().Verify(
            JsonSerializer.Deserialize<Dictionary<string, string>>(message.MetadataJson!), Workspace, Agent, id, message.MessageId, actor);
        Assert.AreEqual(actor, receipt?.User);
        Assert.AreEqual(actor, receipt?.Source.ExternalUser);
        Assert.Contains("member-message", await member.GetStringAsync(Open));
        var projection = await admin.GetFromJsonAsync<JsonElement>(Root + "/agents/" + Agent + "/conversation");
        var messages = projection.GetProperty("messages").EnumerateArray().ToArray();
        Assert.AreEqual("admin", messages.Single(m => m.GetProperty("messageId").GetString() == "admin-history")
            .GetProperty("sourceId").GetString());
        Assert.AreEqual(actor, messages.Single(m => m.GetProperty("messageId").GetString() == "member-message")
            .GetProperty("sourceId").GetString());
    }

    [TestMethod]
    public async Task TC01_MemberTurn_StreamsReplyAndReopensProjectedHistory()
    {
        using var admin = Client("admin");
        var id = await OpenMain(admin);
        using var member = Client("report-manager");
        using var sent = await Send(member, id, "member-question");
        Assert.AreEqual(HttpStatusCode.Accepted, sent.StatusCode);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        using var response = await member.GetAsync($"/api/sessions/{id}/events/stream?afterSequence=0",
            HttpCompletionOption.ResponseHeadersRead, ct);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var stream = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        Assert.AreEqual("id: 1", await stream.ReadLineAsync(ct));

        await using var scope = _factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var lease = await services.GetRequiredService<IExecutionLeaseStore>().TryAcquireAsync("test", TimeSpan.FromMinutes(1), ct);
        Assert.IsNotNull(lease);
        Assert.AreEqual(id, lease.ConversationId);
        var outcome = await services.GetRequiredService<IExecutionRunCoordinator>().ExecuteAsync(lease, ct);
        Assert.AreEqual(TurnTerminalKind.Completed, outcome.Terminal.Kind, outcome.Terminal.ErrorMessage);
        var events = new List<string>();
        while (await stream.ReadLineAsync(ct) is { } line)
        {
            if (!line.StartsWith("data: ", StringComparison.Ordinal)) continue;
            var frame = JsonSerializer.Deserialize<JsonElement>(line[6..]);
            Assert.AreEqual(id, frame.GetProperty("conversationId").GetString());
            events.Add(line);
            if (line.Contains(ConversationEventTypes.TurnCompleted, StringComparison.Ordinal)) break;
        }
        Assert.IsTrue(events.Any(line => line.Contains(ConversationEventTypes.MessageContentAppended)
            && line.Contains("reply-to-report-manager")));
        Assert.Contains("reply-to-report-manager", events.Last());
        await services.GetRequiredService<ConversationProjector>().ProjectAsync(id, ct);
        using var refreshed = Client("report-manager");
        var history = await refreshed.GetFromJsonAsync<JsonElement>(Open, ct);
        var previews = history.GetProperty("history").GetProperty("items").EnumerateArray()
            .Select(item => item.GetProperty("preview").GetString()).ToArray();
        CollectionAssert.AreEquivalent(new[] { "member-question", "reply-to-report-manager" }, previews);
    }

    [TestMethod]
    public async Task SameWorkspaceManager_CannotReadOrSubmitAnotherUsersTaskChat()
    {
        const string task = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        await using var db = await _db.CreateDbContextAsync();
        await WorkspaceTaskSchemaBootstrapper.EnsureCreatedAsync(db);
        db.WorkspaceTasks.Add(new WorkspaceTaskEntity { WorkspaceId = Workspace, TaskId = task, Title = "private" });
        await db.SaveChangesAsync();
        using var admin = Client("admin");
        using var created = await admin.PostAsJsonAsync(Root + "/sessions/ensure-scoped",
            new { scope = "task", agentId = Agent, taskId = task });
        Assert.AreEqual(HttpStatusCode.OK, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sessionId").GetString()!;
        using var manager = Client("report-manager");
        foreach (var url in new[] { $"/api/sessions/{id}/events", $"/api/sessions/{id}/events/stream",
                     $"/api/conversations/{id}/history" })
        {
            using var result = await manager.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
            Assert.AreEqual(HttpStatusCode.NotFound, result.StatusCode, url);
        }
        using var sent = await Send(manager, id, "not-allowed");
        Assert.AreEqual(HttpStatusCode.NotFound, sent.StatusCode);
        Assert.DoesNotContain(id, await manager.GetStringAsync("/api/session/workspace/" + Workspace));
        Assert.IsFalse(await db.ChatExecutionCommands.AnyAsync(c => c.SessionId == id));
    }

    [TestMethod]
    public async Task ReadOnly_CannotCreateOrRepairBinding_WriterCreatesMissingMain()
    {
        using var reader = Client("reader");
        var before = await File.ReadAllTextAsync(_manifest);
        await Denied(await Ensure(reader), "workspace_write_denied");
        await Denied(await reader.PostAsJsonAsync(Root + "/sessions/ensure-scoped",
            new { scope = "resident", agentId = Agent }), "workspace_write_denied");
        Assert.IsNull(await _sessions.FindMainAsync(Workspace, "agent", Agent));
        using var writer = Client("writer");
        var id = await OpenMain(writer);
        Assert.AreEqual("writer", (await _sessions.GetAsync(id))!.OwnerUserId);
        await File.WriteAllTextAsync(_manifest, before);
        Assert.AreEqual(id, await OpenMain(reader));
        Assert.AreEqual(before, await File.ReadAllTextAsync(_manifest));
        Assert.Contains(id, await reader.GetStringAsync(Root + "/agents/status"));
    }

    [TestMethod]
    public async Task AnotherWorkspaceManager_CannotOpenReadSubscribeOrSend()
    {
        using var admin = Client("admin");
        var id = await OpenMain(admin);
        using var outsider = Client("outsider");
        await Denied(await Ensure(outsider));
        foreach (var url in new[] { Open, Root + "/agents/status", "/api/session/workspace/" + Workspace,
                     $"/api/sessions/{id}/events", $"/api/conversations/{id}/history", $"/api/sessions/{id}/events/stream" })
            await Denied(await outsider.GetAsync(url, HttpCompletionOption.ResponseHeadersRead));
        await Denied(await Send(outsider, id, "unauthorized"));
        await Denied(await Send(outsider, id, "spoofed-workspace", "default"));
        await using var db = await _db.CreateDbContextAsync();
        Assert.IsFalse(await db.ChatExecutionCommands.AnyAsync(c => c.SessionId == id));
    }

    [TestMethod]
    public async Task PostAgents_AutoEnsuresMainSession_IsIdempotentWithEnsureMain_AndEnablesDispatch()
    {
        using var admin = Client("admin");
        using var createResponse = await admin.PostAsJsonAsync(Root + "/agents", new
        {
            name = "API 自动主会话助手",
            displayName = "API 自动主会话助手",
            sourceTemplateId = "general-assistant",
        });
        Assert.AreEqual(HttpStatusCode.Created, createResponse.StatusCode, await createResponse.Content.ReadAsStringAsync());
        var created = await createResponse.Content.ReadFromJsonAsync<JsonElement>();
        var agentId = created.GetProperty("agentId").GetString()!;
        var mainSessionId = created.GetProperty("mainSessionId").GetString();
        Assert.IsFalse(string.IsNullOrWhiteSpace(mainSessionId), "POST /agents must auto-ensure MainSessionId.");

        var fetched = await admin.GetFromJsonAsync<JsonElement>($"{Root}/agents/{agentId}");
        Assert.AreEqual(mainSessionId, fetched.GetProperty("mainSessionId").GetString());

        var session = await _sessions.GetAsync(mainSessionId!);
        Assert.IsNotNull(session);
        Assert.AreEqual(SessionRole.Main, session.SessionRole);
        Assert.AreEqual(agentId, session.AgentInstanceId);

        using var ensureResponse = await admin.PostAsJsonAsync(Main, new
        {
            workspaceId = Workspace,
            principalKind = "agent",
            principalId = agentId,
            agentTemplateId = "general-assistant",
        });
        Assert.AreEqual(HttpStatusCode.OK, ensureResponse.StatusCode, await ensureResponse.Content.ReadAsStringAsync());
        Assert.AreEqual(mainSessionId, (await ensureResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sessionId").GetString());

        await using var scope = _factory.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var driver = await sp.GetRequiredService<ILocalHubContact>().DriverAsync(Workspace, "admin", agentId, CancellationToken.None);
        Assert.AreEqual("api", driver, "Newly created API agent must be discoverable via hub_list_peers immediately.");

        var send = await sp.GetRequiredService<IMessageSystem>().SendAsync(new MessageEnvelope
        {
            MessageId = "http-549-direct-" + Guid.NewGuid().ToString("N"),
            RoomId = "default",
            From = new MessageAddress { Kind = MessageEndpointKinds.User, Id = "admin", WorkspaceId = Workspace },
            To = [new MessageAddress { Kind = MessageEndpointKinds.Agent, Id = agentId, WorkspaceId = Workspace }],
            Audience = MessageAudiences.Direct,
            Visibility = MessageVisibilities.Private,
            ContentType = MessageContentTypes.Text,
            Content = "hello-new-agent",
        });
        Assert.HasCount(1, send.DeliveryIds);
    }
}
