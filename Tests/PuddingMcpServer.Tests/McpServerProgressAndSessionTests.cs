using System.Net;
using System.Text.Json;

namespace PuddingMcpServer.Tests;

[TestClass]
[TestCategory("Component.PuddingMcpServer")]
public sealed class McpServerProgressAndSessionTests
{
    [TestMethod]
    public async Task ToolsCall_EmitsProgressNotifications_OnSessionEventStream()
    {
        var session = await McpHttp.InitializeSessionAsync();
        await using var sse = await SseClient.ConnectAsync(TestTokens.Full, session);

        var (response, body) = await McpHttp.PostMcpAsync(
            McpHttp.CallToolJson(TestTools.WaitInbox, "{}", progressToken: "p-1"),
            TestTokens.Full,
            session);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        using (var document = JsonDocument.Parse(body))
        {
            Assert.AreEqual("inbox-ready",
                document.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString());
        }

        var first = await sse.WaitForDataAsync(item =>
            item.Contains("notifications/progress", StringComparison.Ordinal) &&
            item.Contains("waiting for peer", StringComparison.Ordinal));
        var second = await sse.WaitForDataAsync(item =>
            item.Contains("notifications/progress", StringComparison.Ordinal) &&
            item.Contains("reply ready", StringComparison.Ordinal));

        using var firstDocument = JsonDocument.Parse(first);
        var firstParams = firstDocument.RootElement.GetProperty("params");
        Assert.AreEqual("notifications/progress", firstDocument.RootElement.GetProperty("method").GetString());
        Assert.AreEqual("p-1", firstParams.GetProperty("progressToken").GetString());
        Assert.AreEqual(1d, firstParams.GetProperty("progress").GetDouble());
        Assert.AreEqual(2d, firstParams.GetProperty("total").GetDouble());

        using var secondDocument = JsonDocument.Parse(second);
        Assert.AreEqual(2d, secondDocument.RootElement.GetProperty("params").GetProperty("progress").GetDouble());
    }

    [TestMethod]
    public async Task LongToolCall_ReceivesAutomaticHeartbeatProgress()
    {
        var runtime = McpServerTestEnvironment.CreateRuntime(TimeSpan.FromMilliseconds(80));
        await using var host = await McpServerHost.StartAsync(runtime);
        using var client = new HttpClient { BaseAddress = host.BaseAddress, Timeout = TimeSpan.FromSeconds(30) };

        var session = await McpHttp.InitializeSessionAsync(TestTokens.Full, client);
        await using var sse = await SseClient.ConnectAsync(TestTokens.Full, session, client);

        var call = McpHttp.CreateRequest(
            HttpMethod.Post,
            "/mcp",
            TestTokens.Full,
            session,
            jsonBody: McpHttp.CallToolJson(TestTools.Slow, """{"delayMs":450}""", progressToken: "42"));
        var callTask = client.SendAsync(call);

        var heartbeat = await sse.WaitForDataAsync(item =>
            item.Contains("notifications/progress", StringComparison.Ordinal) &&
            item.Contains("heartbeat", StringComparison.Ordinal));
        StringAssert.Contains(heartbeat, "\"progressToken\":\"42\"");

        var callResponse = await callTask;
        Assert.AreEqual(HttpStatusCode.OK, callResponse.StatusCode);
        var callBody = await callResponse.Content.ReadAsStringAsync();
        using (var document = JsonDocument.Parse(callBody))
        {
            Assert.AreEqual("slept:450",
                document.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString());
        }
    }

    [TestMethod]
    public async Task PrincipalRevocationIsScopedAndShutdownClosesRemainingStreams()
    {
        var runtime = McpServerTestEnvironment.CreateRuntime(TimeSpan.Zero);
        var host = await McpServerHost.StartAsync(runtime);
        using var client = new HttpClient { BaseAddress = host.BaseAddress };
        Task? stopping = null;
        try
        {
            var first = await McpHttp.InitializeSessionAsync(TestTokens.Full, client);
            var second = await McpHttp.InitializeSessionAsync(TestTokens.Reduced, client);
            await using var firstStream = await SseClient.ConnectAsync(TestTokens.Full, first, client);
            await using var secondStream = await SseClient.ConnectAsync(TestTokens.Reduced, second, client);
            runtime.Sessions.RevokePrincipal("other", "wb-assistant");
            Assert.AreEqual(2, runtime.Sessions.Count);
            runtime.Sessions.RevokePrincipal("default", "wb-assistant");
            await firstStream.WaitForClosedAsync(TimeSpan.FromSeconds(3));
            Assert.AreEqual(1, runtime.Sessions.Count);
            stopping = host.DisposeAsync().AsTask();
            await stopping.WaitAsync(TimeSpan.FromSeconds(3));
            await secondStream.WaitForClosedAsync(TimeSpan.FromSeconds(3));
            Assert.AreEqual(0, runtime.Sessions.Count);
        }
        finally
        {
            if (stopping is null) await host.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task DeleteSession_InvalidatesSession()
    {
        var session = await McpHttp.InitializeSessionAsync();

        var (before, _) = await McpHttp.PostMcpAsync(
            """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", TestTokens.Full, session);
        Assert.AreEqual(HttpStatusCode.OK, before.StatusCode);

        var delete = McpHttp.CreateRequest(HttpMethod.Delete, "/mcp", TestTokens.Full, session);
        var (deleteResponse, _) = await McpHttp.SendAsync(delete);
        Assert.AreEqual(HttpStatusCode.NoContent, deleteResponse.StatusCode);

        var (after, afterBody) = await McpHttp.PostMcpAsync(
            """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""", TestTokens.Full, session);
        Assert.AreEqual(HttpStatusCode.NotFound, after.StatusCode);
        using var document = JsonDocument.Parse(afterBody);
        Assert.AreEqual(-32004, document.RootElement.GetProperty("error").GetProperty("code").GetInt32());

        var getRequest = McpHttp.CreateRequest(HttpMethod.Get, "/mcp", TestTokens.Full, session);
        var (getAfter, _) = await McpHttp.SendAsync(getRequest);
        Assert.AreEqual(HttpStatusCode.NotFound, getAfter.StatusCode);
    }

    [TestMethod]
    public async Task DeleteSession_RejectsOtherAgent()
    {
        var session = await McpHttp.InitializeSessionAsync(TestTokens.Full);

        var delete = McpHttp.CreateRequest(HttpMethod.Delete, "/mcp", TestTokens.Reduced, session);
        var (response, _) = await McpHttp.SendAsync(delete);

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        var (stillAlive, _) = await McpHttp.PostMcpAsync(
            """{"jsonrpc":"2.0","id":3,"method":"tools/list"}""", TestTokens.Full, session);
        Assert.AreEqual(HttpStatusCode.OK, stillAlive.StatusCode);
    }

    [TestMethod]
    public async Task DeleteSession_ClosesEventStream()
    {
        var session = await McpHttp.InitializeSessionAsync();
        await using var sse = await SseClient.ConnectAsync(TestTokens.Full, session);

        var delete = McpHttp.CreateRequest(HttpMethod.Delete, "/mcp", TestTokens.Full, session);
        var (response, _) = await McpHttp.SendAsync(delete);
        Assert.AreEqual(HttpStatusCode.NoContent, response.StatusCode);

        await sse.WaitForClosedAsync(TimeSpan.FromSeconds(5));
    }

    [TestMethod]
    public async Task GetEventStream_WithoutSession_Returns400()
    {
        var request = McpHttp.CreateRequest(HttpMethod.Get, "/mcp", TestTokens.Full);
        var (response, _) = await McpHttp.SendAsync(request);

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
