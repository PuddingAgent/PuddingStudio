using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using PuddingMcpServer.Contracts;

namespace PuddingMcpServer.Tests;

[TestClass]
[TestCategory("Component.PuddingMcpServer")]
public sealed class McpServerAuthAndOriginTests
{
    private const string InitializeJson =
        """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"tests","version":"1.0"}}}""";

    [TestMethod]
    public void BindScope_RequiresExplicitWildcardAndHostMatchesReceivingInterface()
    {
        Assert.AreEqual("127.0.0.1", new McpServerOptions().BindAddress);
        foreach (var invalid in new[] { "0", "0.0.0", "*", "::", "192.0.2.1", "localhost", "" })
            Assert.Throws<ArgumentException>(() => new McpServerOptions { BindAddress = invalid }.Validate());
        var local = IPAddress.Parse("192.0.2.1");
        Assert.IsTrue(McpHostGuard.IsAllowedHost("192.0.2.1:10596", local));
        foreach (var wrong in new[] { "localhost", "127.0.0.1", "0.0.0.0", "192.0.2.2", "evil.test" })
            Assert.IsFalse(McpHostGuard.IsAllowedHost(wrong, local));
    }

    [TestMethod]
    public async Task Wildcard_UsesRealSocket_StillRequiresBearerAndValidHostAndOrigin()
    {
        var options = new McpServerOptions { BindAddress = "0.0.0.0", Port = 0 };
        await using var server = await McpServerHost.StartAsync(new(options, new TestTokenAuthenticator(), []));
        Assert.AreEqual("0.0.0.0", server.ListenAddress.Host);
        Assert.AreEqual("127.0.0.1", server.BaseAddress.Host);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = server.BaseAddress };
        using var local = await client.GetAsync("/mcp");
        Assert.AreEqual(HttpStatusCode.Unauthorized, local.StatusCode);
        var nic = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(a => a.Address)
            .FirstOrDefault(ip => ip.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip));
        if (nic == null) return; // Loopback-only agents still exercise wildcard binding and host checks.
        var endpoint = new UriBuilder(server.BaseAddress) { Host = nic.ToString(), Path = "/mcp" }.Uri;
        using var denied = await client.GetAsync(endpoint);
        Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
        using var json = await client.GetAsync(new Uri(endpoint, "/api/local-hub/v1/tools/hub_whoami"));
        Assert.AreEqual(HttpStatusCode.Forbidden, json.StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", TestTokens.Full);
        using var initialized = await client.PostAsync(endpoint, new StringContent(InitializeJson, Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.OK, initialized.StatusCode);
        client.DefaultRequestHeaders.Add("Origin", "https://evil.example");
        using var origin = await client.GetAsync(endpoint);
        Assert.AreEqual(HttpStatusCode.Forbidden, origin.StatusCode);
        client.DefaultRequestHeaders.Remove("Origin");
        client.DefaultRequestHeaders.Host = "evil.example";
        using var host = await client.GetAsync(endpoint);
        Assert.AreEqual(HttpStatusCode.Forbidden, host.StatusCode);
    }

    private sealed class McpLimitClock : TimeProvider
    {
        public long Now { get; set; }
        public override long GetTimestamp() => Now;
    }

    [TestMethod]
    public void FailureWindowExpiresAndIgnoresLateCompletions()
    {
        var clock = new McpLimitClock();
        var limiter = new McpAuthFailureLimiter(clock);
        var source = IPAddress.Parse("192.0.2.3");
        Assert.IsTrue(limiter.TryStart(source, out var previous));
        for (int i = 1; i < 10; i++)
            Assert.IsTrue(limiter.TryStart(source, out _));
        Assert.IsFalse(limiter.TryStart(source, out _));
        clock.Now += 60 * clock.TimestampFrequency;
        for (int i = 0; i < 10; i++)
            Assert.IsTrue(limiter.TryStart(source, out _));
        limiter.Release(previous!);
        Assert.IsFalse(limiter.TryStart(source, out _));
    }

    [TestMethod]
    public async Task Wildcard_RestrictsCidrsAndLimitsFailedAuthBySocketPeer()
    {
        var options = new McpServerOptions { BindAddress = "0.0.0.0", AllowedCidrs = ["192.0.2.0/24"] };
        var middleware = new McpServerMiddleware(_ => Task.CompletedTask,
            new McpServerRuntime(options, new TestTokenAuthenticator(), []));
        async Task<int> Request(string ip, string token)
        {
            var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
            context.Request.Path = "/mcp";
            context.Request.Method = "GET";
            context.Connection.LocalIpAddress = IPAddress.Parse("192.0.2.1");
            context.Connection.RemoteIpAddress = IPAddress.Parse(ip);
            context.Request.Host = new("192.0.2.1");
            context.Request.Headers.Authorization = "Bearer " + token;
            context.Request.Headers["X-Forwarded-For"] = "192.0.2.3";
            await middleware.InvokeAsync(context);
            return context.Response.StatusCode;
        }

        Assert.AreEqual(403, await Request("198.51.100.7", TestTokens.Full));
        for (int i = 0; i < 10; i++)
            Assert.AreEqual(401, await Request("192.0.2.2", "invalid"));
        Assert.AreEqual(429, await Request("::ffff:192.0.2.2", "invalid"));
        Assert.AreEqual(401, await Request("192.0.2.3", "invalid"));
        for (int i = 0; i < 12; i++)
            Assert.AreNotEqual(429, await Request("192.0.2.3", TestTokens.Full));
        Assert.Throws<ArgumentException>(() => new McpServerOptions { AllowedCidrs = ["bad"] }.Validate());
    }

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
