using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using PuddingAgentHub;
using PuddingAgentHub.Contracts;
using PuddingMcpHub;
using PuddingMcpServer;
using PuddingMcpServer.Contracts;

[assembly: DoNotParallelize]

namespace PuddingMcpHub.Tests;

[TestClass]
[TestCategory("Component.PuddingMcpHub")]
public sealed class ExternalHubTests
{
    private readonly string root = Directory.CreateTempSubdirectory().FullName;
    private ExternalAgentBindingStore store = null!;
    private HubInboxCoordinator inbox = null!;
    private Simulator studio = null!;
    private BindingIssue issue = null!;
    private McpSessionStore sessions = null!;
    private McpServerHost server = null!;
    private HttpClient client = null!;
    private string Id => issue.Binding.AgentId;
    private string FilePath => Path.Combine(root, "bindings.json");

    [TestInitialize]
    public async Task Start()
    {
        store = new(FilePath);
        issue = store.Create("ws", "owner", new());
        inbox = new(root);
        studio = new();
        var tools = new ExternalHubTools(store, inbox, studio, new());
        var runtime = new McpServerRuntime(new McpServerOptions { Port = 0 }, store, tools.Handlers());
        sessions = runtime.Sessions;
        server = await McpServerHost.StartAsync(runtime);
        client = new() { BaseAddress = server.BaseAddress, Timeout = TimeSpan.FromSeconds(8) };
        client.DefaultRequestHeaders.Authorization = new("Bearer", issue.TokenOnce);
    }

    [TestCleanup]
    public async Task Stop()
    {
        client?.Dispose();
        if (server != null) await server.DisposeAsync();
        Directory.Delete(root, true);
    }

    private Task<HttpResponseMessage> Local(string tool, object args) =>
        client.PostAsJsonAsync("/api/local-hub/v1/tools/hub_" + tool, args);

    private static async Task<JsonElement> Result(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        var value = await response.Content.ReadFromJsonAsync<JsonElement>();
        if (value.TryGetProperty("result", out var rpc)) value = rpc;
        var text = value.GetProperty("content")[0].GetProperty("text").GetString()!;
        Assert.IsFalse(value.GetProperty("isError").GetBoolean(), text);
        return JsonSerializer.Deserialize<JsonElement>(text);
    }

    private async Task Initialize()
    {
        var r = await client.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 1, method = "initialize" });
        client.DefaultRequestHeaders.Add("Mcp-Session-Id", r.Headers.GetValues("Mcp-Session-Id").Single());
    }

    [TestMethod]
    public void NoReverseDependencyOrHeavyRuntime()
    {
        var dependencies = typeof(ExternalHubTools).Assembly.GetReferencedAssemblies()
            .Select(a => a.Name!).Where(n => n.StartsWith("Pudding", StringComparison.Ordinal)).ToArray();
        CollectionAssert.AreEquivalent(new[] { "PuddingAgentHub", "PuddingAgentHub.Contracts",
            "PuddingMcpServer.Contracts" }, dependencies);
        Assert.IsFalse(AppDomain.CurrentDomain.GetAssemblies().Any(a =>
            a.GetName().Name is "PuddingHost" or "PuddingRuntime" or "PuddingPlatform" or "Microsoft.Build" or "Microsoft.CodeAnalysis"));
    }

    [TestMethod]
    public async Task McpWaitOnlyWakesForMatchingReplyAndIsDurable()
    {
        await Initialize();
        var call = client.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 2, method = "tools/call",
            @params = new { name = "hub_send_and_wait", arguments = new { to = "peer", text = "hello", operationId = "op" } } });
        var request = await studio.Accepted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await inbox.AppendAsync(new("other", "ws", Id, "peer", "other", "unrelated", DateTimeOffset.UtcNow));
        await inbox.AppendAsync(new("wrong", "another", Id, "peer", "private", request.MessageId, DateTimeOffset.UtcNow));
        Assert.IsFalse(call.IsCompleted);
        await inbox.AppendAsync(new("answer", "ws", Id, "peer", "world", request.MessageId, DateTimeOffset.UtcNow));
        var answer = await Result(await call.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.AreEqual("ready", answer.GetProperty("status").GetString());
        var message = answer.GetProperty("messages").EnumerateArray().Single();
        Assert.AreEqual("world", message.GetProperty("text").GetString());
        Assert.AreEqual("peer", message.GetProperty("contentOrigin").GetString());
        Assert.HasCount(2, await new HubInboxCoordinator(root).ReadAsync("ws", Id));
    }

    [TestMethod]
    public async Task TimeoutResumeReplayAndAcknowledge()
    {
        var send = new { to = "peer", text = "hello", operationId = "op", timeoutSeconds = 0 };
        var pending = await Result(await Local("send_and_wait", send));
        Assert.AreEqual("pending", pending.GetProperty("status").GetString());
        var correlationId = pending.GetProperty("correlationId").GetString()!;
        await Result(await Local("send_and_wait", send));
        Assert.AreEqual(1, studio.Count);
        var entry = new HubInboxEntry("answer", "ws", Id, "peer", "world", correlationId, DateTimeOffset.UtcNow);
        await inbox.AppendAsync(entry);
        var ready = await Result(await Local("wait_inbox", new { correlationId, from = "peer", timeoutSeconds = 1 }));
        Assert.AreEqual("ready", ready.GetProperty("status").GetString());
        await Result(await Local("ack", new { messageIds = new[] { "answer" } }));
        await inbox.AppendAsync(entry);
        Assert.IsEmpty(await inbox.ReadAsync("ws", Id));
        Assert.IsEmpty(await inbox.ReadAsync("ws", Id, sinceCursor: "answer"));
    }

    [TestMethod]
    [DataRow("revoke")]
    [DataRow("reset")]
    [DataRow("disable")]
    [DataRow("remove")]
    public async Task InvalidationClosesSseAndCancelsBothWaitPaths(string operation)
    {
        await Initialize();
        using var sse = await client.GetAsync("/mcp", HttpCompletionOption.ResponseHeadersRead);
        sse.EnsureSuccessStatusCode();
        using var reader = new StreamReader(await sse.Content.ReadAsStreamAsync());
        Assert.AreEqual(": connected", await reader.ReadLineAsync());
        var wait = client.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 2, method = "tools/call",
            @params = new { name = "hub_wait_inbox", arguments = new { timeoutSeconds = 300 },
                _meta = new { progressToken = "waiting" } } });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        string? line;
        do
        {
            line = await reader.ReadLineAsync(timeout.Token);
            Assert.IsNotNull(line);
        } while (!line.StartsWith("data:", StringComparison.Ordinal));
        Assert.Contains("notifications/progress", line);
        var send = Local("send_and_wait", new { to = "peer", text = "hello", operationId = "op", timeoutSeconds = 300 });
        var request = await studio.Accepted.Task.WaitAsync(timeout.Token);
        Assert.IsFalse(wait.IsCompleted);
        Assert.IsFalse(send.IsCompleted);

        switch (operation)
        {
            case "revoke": store.Revoke("ws", "owner", Id); break;
            case "reset":
                var reset = store.Reset("ws", "owner", Id);
                client.DefaultRequestHeaders.Authorization = new("Bearer", reset.TokenOnce);
                break;
            case "disable":
                store.Update("ws", "owner", Id, new(Enabled: false));
                store.Update("ws", "owner", Id, new(Enabled: true));
                break;
            case "remove": store.Remove("ws", "owner", Id); break;
        }

        Assert.AreEqual(0, sessions.Count);
        var ended = Task.WhenAll(wait, send);
        await reader.ReadToEndAsync(timeout.Token);
        // No new message is needed to wake either waiter.
        foreach (var response in await ended.WaitAsync(timeout.Token))
        {
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.DoesNotContain("private-reply", await response.Content.ReadAsStringAsync());
        }

        if (operation is "reset" or "disable")
        {
            using var oldSession = await client.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 3, method = "tools/list" });
            Assert.AreEqual(HttpStatusCode.NotFound, oldSession.StatusCode);
            await inbox.AppendAsync(new("later", "ws", Id, "peer", "private-reply", request.MessageId, DateTimeOffset.UtcNow));
            Assert.AreEqual("ready", (await Result(await Local("wait_inbox", new { timeoutSeconds = 0 })))
                .GetProperty("status").GetString());
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task RotationDuringAuditWithholdsReadyReply(bool rpc)
    {
        await Initialize();
        await inbox.AppendAsync(new("one", "ws", Id, "peer", "private-reply", "id", DateTimeOffset.UtcNow));
        studio.OnAudit = audit =>
        {
            if (audit.Status == "ready") store.Reset("ws", "owner", Id);
        };
        var arguments = new { timeoutSeconds = 0 };
        using var response = rpc
            ? await client.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 2, method = "tools/call",
                @params = new { name = "hub_wait_inbox", arguments } })
            : await Local("wait_inbox", arguments);
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.DoesNotContain("private-reply", await response.Content.ReadAsStringAsync());
    }

    [TestMethod]
    public async Task WaitRechecksPermissionBeforeReturningConcurrentReply()
    {
        var send = Local("send_and_wait", new { to = "peer", text = "hello", operationId = "op" });
        var request = await studio.Accepted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        store.Update("ws", "owner", Id, new(AllowedHubPermissions: []));
        await inbox.AppendAsync(new("one", "ws", Id, "peer", "private-reply", request.MessageId, DateTimeOffset.UtcNow));
        var body = await (await send.WaitAsync(TimeSpan.FromSeconds(3))).Content.ReadAsStringAsync();
        Assert.Contains("Forbidden", body);
        Assert.DoesNotContain("private-reply", body);
    }

    [TestMethod]
    public async Task PermissionsAreLiveOnSameSession()
    {
        await Initialize();
        async Task<int> Count()
        {
            var response = await client.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 2, method = "tools/list" });
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            return body.GetProperty("result").GetProperty("tools").GetArrayLength();
        }
        Assert.AreEqual(11, await Count());
        var list = await client.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 3, method = "tools/list" });
        var response = await list.Content.ReadFromJsonAsync<JsonElement>();
        foreach (var tool in response.GetProperty("result").GetProperty("tools").EnumerateArray())
            Assert.AreEqual("object", tool.GetProperty("inputSchema").GetProperty("type").ToString());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Local("task_launch", new { })).StatusCode);
        store.Update("ws", "owner", Id, new(AllowedHubPermissions: [.. McpPermissionGroups.All]));
        Assert.AreEqual(16, await Count());
        store.Update("ws", "owner", Id, new(AllowedHubPermissions: []));
        Assert.AreEqual(2, await Count());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Local("read_inbox", new { })).StatusCode);
    }

    [TestMethod]
    public async Task RotateDisableAndRevokeNeverExposeToken()
    {
        async Task Check(HttpStatusCode code) => Assert.AreEqual(code, (await Local("whoami", new { })).StatusCode);
        await Check(HttpStatusCode.OK);
        Assert.IsTrue((await new ExternalAgentBindingStore(FilePath).AuthenticateAsync(issue.TokenOnce)).Succeeded);
        store.Update("ws", "owner", Id, new(Enabled: false));
        await Check(HttpStatusCode.Unauthorized);
        store.Update("ws", "owner", Id, new(Enabled: true));
        var reset = store.Reset("ws", "owner", Id);
        await Check(HttpStatusCode.Unauthorized);
        client.DefaultRequestHeaders.Authorization = new("Bearer", reset.TokenOnce);
        await Check(HttpStatusCode.OK);
        var output = File.ReadAllText(FilePath) + reset + JsonSerializer.Serialize(studio.Audits)
            + JsonSerializer.Serialize(store.List("ws", "owner"));
        Assert.IsFalse(output.Contains("pdm_", StringComparison.Ordinal));
        store.Revoke("ws", "owner", Id);
        await Check(HttpStatusCode.Unauthorized);
    }

    [TestMethod]
    public async Task RemoveForgetsBindingAndInvalidatesTokenAcrossReload()
    {
        Assert.AreEqual(HttpStatusCode.OK, (await Local("whoami", new { })).StatusCode);
        Assert.ThrowsExactly<KeyNotFoundException>(() => store.Remove("other", "owner", Id));
        Assert.ThrowsExactly<KeyNotFoundException>(() => store.Remove("ws", "other", Id));

        store.Remove("ws", "owner", Id);

        Assert.IsEmpty(store.List("ws", "owner"));
        Assert.IsNull(store.Find("ws", Id));
        Assert.IsFalse((await new ExternalAgentBindingStore(FilePath).AuthenticateAsync(issue.TokenOnce)).Succeeded);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Local("whoami", new { })).StatusCode);
        var persisted = File.ReadAllText(FilePath);
        Assert.IsFalse(persisted.Contains(Id, StringComparison.Ordinal));
        Assert.IsFalse(persisted.Contains("pdm_", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task SpoofingAndCrossWorkspaceAreRejected()
    {
        Assert.ThrowsExactly<KeyNotFoundException>(() => store.Reset("other", "owner", Id));
        Assert.ThrowsExactly<KeyNotFoundException>(() => store.Reset("ws", "other", Id));
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Local("whoami", new { workspaceId = "other" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Local("send_message", new { from = "fake" })).StatusCode);
        var denied = await Local("send_message", new { to = "foreign", text = "test", operationId = "one" });
        Assert.IsTrue((await denied.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("isError").GetBoolean());
        Assert.AreEqual(0, studio.Count);
    }

    [TestMethod]
    public async Task WaitFilterIsAllowedOnlyAtArgumentRootOnBothEndpoints()
    {
        await Initialize();
        await inbox.AppendAsync(new("one", "ws", Id, "peer", "ok", "id", DateTimeOffset.UtcNow));
        Task<HttpResponseMessage> Rpc(object arguments) => client.PostAsJsonAsync("/mcp",
            new { jsonrpc = "2.0", id = 2, method = "tools/call", @params = new { name = "hub_wait_inbox", arguments } });
        var filter = new { from = "peer", timeoutSeconds = 0 };
        Assert.AreEqual("ready", (await Result(await Rpc(filter))).GetProperty("status").GetString());
        Assert.AreEqual("ready", (await Result(await Local("wait_inbox", filter))).GetProperty("status").GetString());
        foreach (var args in new object[] { new { nested = filter }, new { from = "peer", senderId = "x" },
                     new { sender_id = "x" } })
        {
            Assert.AreEqual(HttpStatusCode.BadRequest, (await Rpc(args)).StatusCode);
            Assert.AreEqual(HttpStatusCode.BadRequest, (await Local("wait_inbox", args)).StatusCode);
        }
    }

    [TestMethod]
    public async Task BudgetAndTimeoutCheckedBeforeDispatch()
    {
        store.Update("ws", "owner", Id, new(BudgetPolicy: new(1, 1)));
        var send = new { to = "peer", text = "hello", operationId = "op", timeoutSeconds = 301 };
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Local("send_and_wait", send)).StatusCode);
        Assert.AreEqual(0, studio.Count);
        await Result(await Local("send_and_wait", send with { timeoutSeconds = 0 }));
        var denied = await Local("send_and_wait", send with { operationId = "two", timeoutSeconds = 0 });
        Assert.Contains("MessageBudgetExceeded", await denied.Content.ReadAsStringAsync());
        Assert.AreEqual(1, studio.Count);
    }

    [TestMethod]
    public async Task CancellationAndTimeoutLeaveTheNextReplyAvailable()
    {
        using var cancel = new CancellationTokenSource();
        var waiting = inbox.WaitAsync("ws", Id, "id", "peer", TimeSpan.FromSeconds(30), cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => waiting);
        var pending = await inbox.WaitAsync("ws", Id, "id", "peer", TimeSpan.FromMilliseconds(20));
        Assert.AreEqual("pending", pending.Status);
        await inbox.AppendAsync(new("one", "ws", Id, "peer", "hello", "id", DateTimeOffset.UtcNow));
        var resumed = await new HubInboxCoordinator(root).WaitAsync("ws", Id, "id", "peer", TimeSpan.Zero);
        Assert.AreEqual("ready", resumed.Status);
        Assert.AreEqual("one", resumed.Messages.Single().Id);
    }

    private sealed class Simulator : IExternalHubBackend
    {
        public TaskCompletionSource<HubDispatch> Accepted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Count { get; private set; }
        public Action<HubAudit>? OnAudit { get; set; }
        public List<HubAudit> Audits { get; } = [];
        public Task<HubDirectory> DirectoryAsync(ExternalAgentBinding b, CancellationToken ct) =>
            Task.FromResult(new HubDirectory("workspace", "path", [
                new(new("ws", "owner", "peer"), "peer", "Service", "api", true),
                new(new("other", "owner", "foreign"), "other", "Service", "api", true)]));
        public Task<bool> AlreadySentAsync(ExternalAgentBinding b, HubDispatch m, CancellationToken ct) =>
            Task.FromResult(Accepted.Task.IsCompletedSuccessfully && Accepted.Task.Result.MessageId == m.MessageId);
        public Task DispatchAsync(ExternalAgentBinding b, HubDispatch m, CancellationToken ct)
        {
            Count++;
            Accepted.TrySetResult(m);
            return Task.CompletedTask;
        }
        public Task<object> ExecuteAsync(ExternalAgentBinding b, HubAction action, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task AuditAsync(HubAudit audit, CancellationToken ct)
        {
            OnAudit?.Invoke(audit);
            lock (Audits) Audits.Add(audit);
            return Task.CompletedTask;
        }
    }
}
