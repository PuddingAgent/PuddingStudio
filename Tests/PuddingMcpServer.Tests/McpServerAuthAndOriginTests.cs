using System.Net;

namespace PuddingMcpServer.Tests;

[TestClass]
[TestCategory("Component.PuddingMcpServer")]
public sealed class McpServerAuthAndOriginTests
{
    private const string InitializeJson =
        """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"tests","version":"1.0"}}}""";

    [TestMethod]
    public async Task MissingToken_Returns401WithBearerChallenge()
    {
        var (response, _) = await McpHttp.PostMcpAsync(InitializeJson, token: null);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.IsTrue(response.Headers.WwwAuthenticate.ToString().Contains("Bearer", StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    public async Task InvalidToken_Returns401()
    {
        var (response, _) = await McpHttp.PostMcpAsync(InitializeJson, token: "pdm_not_a_real_token");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task DisabledAgent_Returns401()
    {
        var (response, _) = await McpHttp.PostMcpAsync(InitializeJson, TestTokens.Disabled);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task LocalHub_MissingToken_Returns401()
    {
        var (response, _) = await McpHttp.PostLocalToolAsync(TestTools.Echo, """{"text":"hi"}""", token: null);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    [DataRow("http://evil.example")]
    [DataRow("https://evil.example:8443")]
    [DataRow("null")]
    public async Task ExternalOrigin_Returns403(string origin)
    {
        var (response, _) = await McpHttp.PostMcpAsync(InitializeJson, TestTokens.Full, origin: origin);

        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    [DataRow("http://localhost:5173")]
    [DataRow("http://127.0.0.1:8080")]
    public async Task LocalOrigin_IsAllowed(string origin)
    {
        var (response, _) = await McpHttp.PostMcpAsync(InitializeJson, TestTokens.Full, origin: origin);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
    }

    [TestMethod]
    [DataRow("evil.com")]
    [DataRow("evil.com:8080")]
    [DataRow("127.0.0.1.evil.com")]
    [DataRow("[::1]:8080")]
    public async Task NonLoopbackHost_Returns403(string host)
    {
        var (response, _) = await McpHttp.PostMcpAsync(InitializeJson, TestTokens.Full, host: host);

        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    [DataRow("localhost:43210")]
    [DataRow("127.0.0.1:43210")]
    [DataRow("LOCALHOST")]
    public async Task LoopbackHost_IsAllowed(string host)
    {
        var (response, _) = await McpHttp.PostMcpAsync(InitializeJson, TestTokens.Full, host: host);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
    }

    [TestMethod]
    public async Task LocalHub_ExternalOrigin_Returns403()
    {
        var (response, _) = await McpHttp.PostLocalToolAsync(
            TestTools.Echo, """{"text":"hi"}""", TestTokens.Full, origin: "http://evil.example");

        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }
}
