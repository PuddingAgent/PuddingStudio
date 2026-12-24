using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PuddingMcpServer.Contracts;

namespace PuddingMcpServer.Tests;

[TestClass]
[TestCategory("Component.PuddingMcpServer")]
public sealed class McpHardeningTests
{
    [TestMethod]
    public async Task ExplicitNullIdIsInvalidButMissingIdIsNotification()
    {
        var (response, body) = await McpHttp.PostMcpAsync("""{"jsonrpc":"2.0","method":"ping","id":null}""", TestTokens.Full);
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        var result = JsonSerializer.Deserialize<JsonElement>(body);
        Assert.AreEqual(-32600, result.GetProperty("error").GetProperty("code").GetInt32());
        Assert.AreEqual(JsonValueKind.Null, result.GetProperty("id").ValueKind);
        var notification = await McpHttp.PostMcpAsync("""{"jsonrpc":"2.0","method":"ping"}""", TestTokens.Full);
        Assert.AreEqual(HttpStatusCode.Accepted, notification.Response.StatusCode);
    }

    [TestMethod]
    [DataRow("""{"jsonrpc":"2.0","method":"tools/call","id":"opaque","params":{"arguments":{"actorId":"x"}}}""", null, -32600)]
    [DataRow("""{"jsonrpc":"2.0","method":"tools/list","id":42}""", null, -32600)]
    [DataRow("""{"jsonrpc":"2.0","method":"tools/call","id":"missing"}""", "expired", -32004)]
    public async Task RejectionEchoesRequestId(string request, string? session, int code)
    {
        var (_, body) = await McpHttp.PostMcpAsync(request, TestTokens.Full, session);
        var result = JsonSerializer.Deserialize<JsonElement>(body);
        Assert.AreEqual(code, result.GetProperty("error").GetProperty("code").GetInt32());
        Assert.AreEqual(JsonSerializer.Deserialize<JsonElement>(request).GetProperty("id").GetRawText(),
            result.GetProperty("id").GetRawText());
    }

    [TestMethod]
    public async Task SessionAdmissionIsAtomicAndReturnsCapacityOnClose()
    {
        var runtime = McpServerTestEnvironment.CreateRuntime(TimeSpan.Zero);
        var sessions = runtime.Sessions;
        var user = (await runtime.AuthenticateAsync(TestTokens.Full, default)).Principal!;
        Parallel.For(0, 80, _ => sessions.Create(user));
        Assert.AreEqual(32, sessions.Count);
        await using var host = await McpServerHost.StartAsync(runtime);
        using var client = new HttpClient { BaseAddress = host.BaseAddress };
        using var request = McpHttp.CreateRequest(HttpMethod.Post, "/mcp", TestTokens.Full,
            jsonBody: """{"jsonrpc":"2.0","id":3,"method":"initialize"}""");
        using var response = await client.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.IsFalse(response.Headers.Contains("Mcp-Session-Id"));
        Parallel.For(0, 300, i => sessions.Create(user with { AgentId = $"peer-{i}" }));
        Assert.AreEqual(256, sessions.Count);
        Assert.IsNull(sessions.Create(user with { WorkspaceId = "other" }));
        sessions.RevokePrincipal(user.WorkspaceId, user.AgentId);
        Assert.AreEqual(224, sessions.Count);
        Assert.IsNotNull(sessions.Create(user));
    }

    [TestMethod]
    public async Task SlowSubscriberDropsOldestAndSubscriptionCountIsBounded()
    {
        var runtime = McpServerTestEnvironment.CreateRuntime(TimeSpan.Zero);
        var user = (await runtime.AuthenticateAsync(TestTokens.Full, default)).Principal!;
        var session = runtime.Sessions.Create(user)!;
        Assert.IsTrue(session.TrySubscribe(out var slow));
        for (int i = 0; i < 3; i++) Assert.IsTrue(session.TrySubscribe(out _));
        Assert.IsFalse(session.TrySubscribe(out _));
        for (int i = 0; i < 80; i++) session.Publish(i.ToString());
        var values = new List<string>();
        while (slow.Reader.TryRead(out var item)) values.Add(item);
        Assert.HasCount(64, values);
        Assert.AreEqual("16", values.First());
        Assert.AreEqual("79", values.Last());
        session.Unsubscribe(slow);
        Assert.IsTrue(session.TrySubscribe(out _));
        runtime.Sessions.CloseAll();
        Assert.IsFalse(session.TrySubscribe(out _));
    }

    [TestMethod]
    public async Task MissingAddressStopsAndDisposesStartedServer()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        var server = new AddresslessServer();
        builder.Services.AddSingleton<IServer>(_ => server);
        var runtime = McpServerTestEnvironment.CreateRuntime(TimeSpan.Zero);
        var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            McpServerHost.StartApplicationAsync(builder.Build(), runtime, default));
        Assert.Contains("listening address", error.Message);
        CollectionAssert.AreEqual(new[] { "start", "stop", "dispose" }, server.Events);
    }

    private sealed class AddresslessServer : IServer
    {
        public List<string> Events { get; } = [];
        public IFeatureCollection Features { get; } = new FeatureCollection();
        public Task StartAsync<TContext>(IHttpApplication<TContext> application, CancellationToken ct) where TContext : notnull
        {
            Events.Add("start");
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken ct)
        {
            Events.Add("stop");
            return Task.CompletedTask;
        }
        public void Dispose() => Events.Add("dispose");
    }

    [TestMethod]
    [DataRow("authentication", 500)]
    [DataRow("local tool", 500)]
    [DataRow("tools/call", 200)]
    public async Task InternalErrorsLogOnlySafeDiagnostics(string stage, int status)
    {
        var auth = new TestTokenAuthenticator();
        var user = (await auth.AuthenticateAsync(TestTokens.Full)).Principal!;
        var tool = new DelegateTool(new() { Name = "broken", Description = "Throw", InputSchemaJson = "{}" },
            (_, _, _, _) => throw new IOException("Bearer " + TestTokens.Full));
        var runtime = new McpServerRuntime(new() { Port = 0 }, stage == "authentication" ? new BrokenAuth() : auth, [tool]);
        var logger = new CaptureLogger();
        var middleware = new McpServerMiddleware(_ => Task.CompletedTask, runtime, logger: logger);
        var context = new DefaultHttpContext { TraceIdentifier = "trace-42" };
        context.Request.Host = new HostString("localhost");
        context.Request.Method = "POST";
        context.Request.Headers.Authorization = "Bearer " + TestTokens.Full;
        context.Request.Path = stage == "local tool" ? "/api/local-hub/v1/tools/broken" : "/mcp";
        if (stage == "tools/call")
        {
            context.Request.Headers["Mcp-Session-Id"] = runtime.Sessions.Create(user)!.Id;
            context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(McpHttp.CallToolJson("broken", "{}")));
        }
        using var response = new MemoryStream();
        context.Response.Body = response;
        await middleware.InvokeAsync(context);
        var body = Encoding.UTF8.GetString(response.ToArray());
        Assert.AreEqual(status, context.Response.StatusCode, body);
        if (status == 200) Assert.Contains("-32603", body);
        Assert.HasCount(1, logger.Errors);
        Assert.Contains(stage, logger.Errors[0]);
        Assert.Contains("IOException", logger.Errors[0]);
        Assert.Contains("trace-42", logger.Errors[0]);
        Assert.DoesNotContain(TestTokens.Full, logger.Errors[0] + body);
    }

    private sealed class BrokenAuth : IMcpTokenAuthenticator
    {
        public ValueTask<McpAuthResult> AuthenticateAsync(string accessToken, CancellationToken cancellationToken = default) =>
            throw new IOException(accessToken);
    }

    private sealed class CaptureLogger : ILogger<McpServerMiddleware>
    {
        public List<string> Errors { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error,
            Func<TState, Exception?, string> formatter)
        {
            if (level == LogLevel.Error) Errors.Add(formatter(state, error) + error);
        }
    }

    [TestMethod]
    public async Task LocalOkDescribesTransportIndependentlyOfToolError()
    {
        var (response, body) = await McpHttp.PostLocalToolAsync(TestTools.Fail, "{}", TestTokens.Full);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var result = JsonSerializer.Deserialize<JsonElement>(body);
        Assert.IsTrue(result.GetProperty("ok").GetBoolean());
        Assert.IsTrue(result.GetProperty("isError").GetBoolean());
    }
}
