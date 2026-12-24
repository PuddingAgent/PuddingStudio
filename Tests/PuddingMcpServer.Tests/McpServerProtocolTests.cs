using System.Net;
using System.Text.Json;

namespace PuddingMcpServer.Tests;

[TestClass]
[TestCategory("Component.PuddingMcpServer")]
public sealed class McpServerProtocolTests
{
    [TestMethod]
    public async Task Initialize_ReturnsProtocolVersionAndServerInfo()
    {
        var request = McpHttp.CreateRequest(
            HttpMethod.Post,
            "/mcp",
            TestTokens.Full,
            jsonBody: """{"jsonrpc":"2.0","id":"init-1","method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"tests","version":"1.0"}}}""");
        var (response, body) = await McpHttp.SendAsync(request);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsTrue(response.Headers.TryGetValues("Mcp-Session-Id", out var sessions));
        Assert.IsFalse(string.IsNullOrWhiteSpace(sessions!.First()));

        using var document = JsonDocument.Parse(body);
        var result = document.RootElement.GetProperty("result");
        Assert.AreEqual("2025-03-26", result.GetProperty("protocolVersion").GetString());
        Assert.AreEqual("pudding-mcp-server", result.GetProperty("serverInfo").GetProperty("name").GetString());
        Assert.AreEqual(JsonValueKind.Object, result.GetProperty("capabilities").GetProperty("tools").ValueKind);
    }

    [TestMethod]
    public async Task ToolsList_TrimsToolsByPermission()
    {
        var fullSession = await McpHttp.InitializeSessionAsync(TestTokens.Full);
        var reducedSession = await McpHttp.InitializeSessionAsync(TestTokens.Reduced);

        var fullNames = await ListToolNamesAsync(TestTokens.Full, fullSession);
        var reducedNames = await ListToolNamesAsync(TestTokens.Reduced, reducedSession);

        CollectionAssert.Contains(fullNames, TestTools.TaskCreate);
        CollectionAssert.Contains(fullNames, TestTools.WhoAmI);
        CollectionAssert.DoesNotContain(reducedNames, TestTools.TaskCreate);
        CollectionAssert.Contains(reducedNames, TestTools.WhoAmI);
        CollectionAssert.Contains(reducedNames, TestTools.Echo);
    }

    [TestMethod]
    public async Task ToolsList_IncludesInputSchema()
    {
        var session = await McpHttp.InitializeSessionAsync();
        var (response, body) = await McpHttp.PostMcpAsync(
            """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""", TestTokens.Full, session);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(body);
        var tools = document.RootElement.GetProperty("result").GetProperty("tools");
        var echo = tools.EnumerateArray().Single(tool => tool.GetProperty("name").GetString() == TestTools.Echo);
        Assert.AreEqual("object", echo.GetProperty("inputSchema").GetProperty("type").GetString());
    }

    [TestMethod]
    public async Task ToolsCall_EchoRoundtrip_Succeeds()
    {
        var session = await McpHttp.InitializeSessionAsync();

        var (response, body) = await McpHttp.PostMcpAsync(
            McpHttp.CallToolJson(TestTools.Echo, """{"text":"hello"}"""), TestTokens.Full, session);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(body);
        var result = document.RootElement.GetProperty("result");
        Assert.IsFalse(result.GetProperty("isError").GetBoolean());
        Assert.AreEqual("echo:hello", result.GetProperty("content")[0].GetProperty("text").GetString());
    }

    [TestMethod]
    public async Task ToolsCall_UsesBoundIdentity_NotRequestBody()
    {
        var session = await McpHttp.InitializeSessionAsync();

        var (_, body) = await McpHttp.PostMcpAsync(
            McpHttp.CallToolJson(TestTools.WhoAmI), TestTokens.Full, session);

        using var document = JsonDocument.Parse(body);
        var text = document.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString();
        using var identity = JsonDocument.Parse(text!);
        Assert.AreEqual("wb-assistant", identity.RootElement.GetProperty("agentId").GetString());
        Assert.AreEqual("default", identity.RootElement.GetProperty("workspaceId").GetString());
    }

    [TestMethod]
    public async Task ToolsCall_UnknownTool_ReturnsInvalidParamsError()
    {
        var session = await McpHttp.InitializeSessionAsync();

        var (response, body) = await McpHttp.PostMcpAsync(
            McpHttp.CallToolJson("hub_does_not_exist"), TestTokens.Full, session);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(body);
        var error = document.RootElement.GetProperty("error");
        Assert.AreEqual(-32602, error.GetProperty("code").GetInt32());
        StringAssert.Contains(error.GetProperty("message").GetString(), "Unknown tool");
        Assert.IsFalse(document.RootElement.TryGetProperty("result", out _));
    }

    [TestMethod]
    public async Task ToolsCall_ForbiddenTool_ReturnsNotPermittedError()
    {
        var session = await McpHttp.InitializeSessionAsync(TestTokens.Reduced);

        var (response, body) = await McpHttp.PostMcpAsync(
            McpHttp.CallToolJson(TestTools.TaskCreate, """{"title":"x"}"""), TestTokens.Reduced, session);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(body);
        var error = document.RootElement.GetProperty("error");
        Assert.AreEqual(-32003, error.GetProperty("code").GetInt32());
        Assert.IsFalse(document.RootElement.TryGetProperty("result", out _));
    }

    [TestMethod]
    public async Task ToolsCall_MissingArgument_ReturnsInvalidParamsError()
    {
        var session = await McpHttp.InitializeSessionAsync();

        var (_, body) = await McpHttp.PostMcpAsync(
            McpHttp.CallToolJson(TestTools.Echo, "{}"), TestTokens.Full, session);

        using var document = JsonDocument.Parse(body);
        var error = document.RootElement.GetProperty("error");
        Assert.AreEqual(-32602, error.GetProperty("code").GetInt32());
        StringAssert.Contains(error.GetProperty("message").GetString(), "text");
    }

    [TestMethod]
    public async Task ToolsCall_HandlerError_ReturnsIsErrorTrue()
    {
        var session = await McpHttp.InitializeSessionAsync();

        var (_, body) = await McpHttp.PostMcpAsync(
            McpHttp.CallToolJson(TestTools.Fail), TestTokens.Full, session);

        using var document = JsonDocument.Parse(body);
        var result = document.RootElement.GetProperty("result");
        Assert.IsTrue(result.GetProperty("isError").GetBoolean());
        Assert.AreEqual("tool-level failure", result.GetProperty("content")[0].GetProperty("text").GetString());
    }

    [TestMethod]
    public async Task ToolsCall_IdentityFieldInParams_IsRejected()
    {
        var session = await McpHttp.InitializeSessionAsync();
        const string payload =
            """{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"hub_whoami","arguments":{},"workspaceId":"other-workspace"}}""";

        var (response, body) = await McpHttp.PostMcpAsync(payload, TestTokens.Full, session);

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        using var document = JsonDocument.Parse(body);
        Assert.AreEqual(-32600, document.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        StringAssert.Contains(document.RootElement.GetProperty("error").GetProperty("message").GetString(), "workspaceId");
    }

    [TestMethod]
    public async Task ToolsCall_IdentityFieldInArguments_IsRejected()
    {
        var session = await McpHttp.InitializeSessionAsync();

        var (response, body) = await McpHttp.PostMcpAsync(
            McpHttp.CallToolJson(TestTools.WhoAmI, """{"agentId":"someone-else"}"""), TestTokens.Full, session);

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        using var document = JsonDocument.Parse(body);
        Assert.AreEqual(-32600, document.RootElement.GetProperty("error").GetProperty("code").GetInt32());
    }

    [TestMethod]
    [DataRow("""{"from":"fake"}""")]
    [DataRow("""{"senderId":"fake"}""")]
    [DataRow("""{"sender_id":"fake"}""")]
    [DataRow("""{"meta":{"actorId":"fake"}}""")]
    [DataRow("""{"meta":[[{"SENDER_ID":"fake"}]]}""")]
    public async Task BothEndpoints_RejectIdentityBeforeDispatch(string args)
    {
        var session = await McpHttp.InitializeSessionAsync();
        // The test handler deliberately ignores extra fields and does not opt in to a from filter.
        const string tool = TestTools.WaitInbox;
        var (rpc, rpcBody) = await McpHttp.PostMcpAsync(McpHttp.CallToolJson(tool, args), TestTokens.Full, session);
        var (local, localBody) = await McpHttp.PostLocalToolAsync(tool, args, TestTokens.Full);
        Assert.AreEqual(HttpStatusCode.BadRequest, rpc.StatusCode, rpcBody);
        Assert.AreEqual(HttpStatusCode.BadRequest, local.StatusCode, localBody);
        using var json = JsonDocument.Parse(rpcBody);
        using var fallback = JsonDocument.Parse(localBody);
        var error = json.RootElement.GetProperty("error");
        Assert.AreEqual(-32600, error.GetProperty("code").GetInt32());
        Assert.AreEqual("identity_field_rejected", error.GetProperty("data").GetProperty("code").GetString());
        Assert.AreEqual("identity_field_rejected", fallback.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [TestMethod]
    public async Task ToolsList_WithoutSessionHeader_Returns400()
    {
        var (response, body) = await McpHttp.PostMcpAsync(
            """{"jsonrpc":"2.0","id":3,"method":"tools/list"}""", TestTokens.Full);

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        using var document = JsonDocument.Parse(body);
        StringAssert.Contains(document.RootElement.GetProperty("error").GetProperty("message").GetString(), "Mcp-Session-Id");
    }

    [TestMethod]
    public async Task ToolsList_SessionOwnedByAnotherAgent_Returns404()
    {
        var session = await McpHttp.InitializeSessionAsync(TestTokens.Full);

        var (response, _) = await McpHttp.PostMcpAsync(
            """{"jsonrpc":"2.0","id":4,"method":"tools/list"}""", TestTokens.Reduced, session);

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task Ping_ReturnsEmptyResult()
    {
        var session = await McpHttp.InitializeSessionAsync();

        var (response, body) = await McpHttp.PostMcpAsync(
            """{"jsonrpc":"2.0","id":5,"method":"ping"}""", TestTokens.Full, session);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(body);
        Assert.AreEqual(JsonValueKind.Object, document.RootElement.GetProperty("result").ValueKind);
    }

    [TestMethod]
    public async Task UnknownMethod_ReturnsMethodNotFound()
    {
        var session = await McpHttp.InitializeSessionAsync();

        var (_, body) = await McpHttp.PostMcpAsync(
            """{"jsonrpc":"2.0","id":6,"method":"resources/list"}""", TestTokens.Full, session);

        using var document = JsonDocument.Parse(body);
        Assert.AreEqual(-32601, document.RootElement.GetProperty("error").GetProperty("code").GetInt32());
    }

    private static async Task<List<string>> ListToolNamesAsync(string token, string session)
    {
        var (response, body) = await McpHttp.PostMcpAsync(
            """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""", token, session);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty("result").GetProperty("tools")
            .EnumerateArray()
            .Select(tool => tool.GetProperty("name").GetString()!)
            .ToList();
    }
}
