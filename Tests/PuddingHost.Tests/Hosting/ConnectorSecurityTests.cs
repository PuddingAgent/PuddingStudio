using System.Net.WebSockets;
using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingAgent.Connectors;
using PuddingAgent.Controllers;
using PuddingCode.Platform;

namespace PuddingHost.Tests.Hosting;

public sealed class ConnectorSecurityTests
{
    private const string Body = "事件\n";
    private readonly string _secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private readonly List<PuddingIngressEnvelope> _events = [];

    private ConnectorContext Context() => new()
    {
        Log = _ => { },
        OnEventReceived = (envelope, _) => { _events.Add(envelope); return Task.CompletedTask; }
    };

    private WebhookConnector Webhook(bool configured = true, ILogger<WebhookConnector>? logger = null) => new(
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Webhook:SigningSecret"] = configured ? _secret : null,
            ["Jwt:Key"] = configured ? null : _secret
        }).Build(), null!, logger ?? NullLogger<WebhookConnector>.Instance);

    private string Sign(string body) => Convert.ToHexString(
        HMACSHA256.HashData(Encoding.UTF8.GetBytes(_secret), Encoding.UTF8.GetBytes(body)));

    private sealed class WebhookLog : ILogger<WebhookConnector>, ILogger<WebhookController>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }

    [Fact]
    public async Task Webhook_InvalidSignatureKeepsSecretAndBothSignaturesOutOfLogsAndDiagnostics()
    {
        var log = new WebhookLog();
        var webhook = Webhook(logger: log);
        await webhook.StartAsync(Context());
        var http = new DefaultHttpContext();
        var controller = new WebhookController(webhook, log) { ControllerContext = new() { HttpContext = http } };
        var supplied = Sign(Body + " ");
        http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(Body));
        http.Request.Headers["X-Webhook-Signature"] = "sha256=" + supplied;

        Assert.IsType<UnauthorizedObjectResult>(await controller.ReceiveWebhook("test", default));
        Assert.Empty(_events);
        var diagnostics = await webhook.GetDiagnosticsAsync();
        Assert.Equal(1, diagnostics.Errors);
        var output = string.Join("\n", log.Messages.Append(diagnostics.LastError));
        foreach (var sensitive in new[] { _secret, supplied, Sign(Body) })
            Assert.False(output.Contains(sensitive, StringComparison.OrdinalIgnoreCase), "Webhook 验签失败暴露了密钥或签名");
    }

    [Fact]
    public async Task Webhook_RejectsBothSignatureHeadersBeforeReadingBody()
    {
        var webhook = Webhook();
        await webhook.StartAsync(Context());
        var http = new DefaultHttpContext();
        var controller = new WebhookController(webhook, NullLogger<WebhookController>.Instance)
            { ControllerContext = new() { HttpContext = http } };
        http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(Body));
        http.Request.Headers["X-Webhook-Signature"] = Sign(Body);
        http.Request.Headers["X-Hub-Signature-256"] = "sha256=" + Sign(Body);

        Assert.IsType<UnauthorizedObjectResult>(await controller.ReceiveWebhook("test", default));
        Assert.Equal(0, http.Request.Body.Position);
        Assert.Empty(_events);
    }

    [Fact]
    public void Webhook_RejectsUnresolvedSecretReference()
    {
        const string reference = "{{vault:test-reference}}";
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["Webhook:SigningSecret"] = reference }).Build();
        var webhook = new WebhookConnector(config, null!, NullLogger<WebhookConnector>.Instance);
        var signature = HMACSHA256.HashData(Encoding.UTF8.GetBytes(reference), Encoding.UTF8.GetBytes(Body));
        Assert.False(webhook.VerifySignature(Body, Convert.ToHexString(signature)));
    }

    [Fact]
    public async Task Webhook_FailsClosedWithoutSignatureOrDedicatedSecret()
    {
        var webhook = Webhook();
        await webhook.StartAsync(Context());
        foreach (var signature in new[] { null, "", " ", "sha256=", new string('Z', 64), Sign(Body + " ") })
            Assert.False(await webhook.HandleIncomingAsync("test", Body, signature));
        Assert.False(await Webhook(false).HandleIncomingAsync("test", Body, Sign(Body)));
        Assert.Empty(_events);
        Assert.Equal(0, (await webhook.GetDiagnosticsAsync()).MessagesReceived);
    }

    [Theory]
    [InlineData("X-Webhook-Signature", false)]
    [InlineData("X-Hub-Signature-256", true)]
    public async Task Webhook_ValidatesExactUtf8AndDoesNotForwardCredentials(string header, bool prefixed)
    {
        var webhook = Webhook();
        await webhook.StartAsync(Context());
        var http = new DefaultHttpContext();
        var controller = new WebhookController(webhook, NullLogger<WebhookController>.Instance)
            { ControllerContext = new() { HttpContext = http } };
        http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(Body));
        http.Request.Headers["X-Session-Id"] = "session";
        Assert.IsType<UnauthorizedObjectResult>(await controller.ReceiveWebhook("test", default));
        http.Request.Headers[header] = prefixed ? "sha256=" + Sign(Body).ToLowerInvariant() : Sign(Body);
        Assert.IsType<AcceptedResult>(await controller.ReceiveWebhook("test", default));
        var evt = Assert.Single(_events);
        Assert.Equal(Body, evt.MessageText);
        Assert.Equal("session", evt.CorrelationId);
        Assert.False(evt.Metadata.ContainsKey(header));

        http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("\uFEFF" + Body));
        Assert.IsType<UnauthorizedObjectResult>(await controller.ReceiveWebhook("test", default));
        http.Request.Body = new MemoryStream([0xFF]);
        Assert.IsType<BadRequestObjectResult>(await controller.ReceiveWebhook("test", default));
        http.Request.Headers.Append(header, Sign(Body));
        Assert.IsType<UnauthorizedObjectResult>(await controller.ReceiveWebhook("test", default));
        Assert.Single(_events);
    }

    [Fact]
    public void Webhook_LimitsRequestSize()
    {
        var action = typeof(WebhookController).GetMethod(nameof(WebhookController.ReceiveWebhook))!;
        var limit = action.GetCustomAttribute<RequestSizeLimitAttribute>();
        Assert.NotNull(limit);
        Assert.Equal(1024 * 1024, ((Microsoft.AspNetCore.Http.Metadata.IRequestSizeLimitMetadata)limit).MaxRequestBodySize);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public async Task Socket_RejectsMissingIdentityBeforeReadingFrames(string? user)
    {
        using var connector = new WebSocketConnector(NullLogger<WebSocketConnector>.Instance);
        await connector.StartAsync(Context());
        using var stream = new MemoryStream();
        using var socket = WebSocket.CreateFromStream(stream, true, null, Timeout.InfiniteTimeSpan);
        await connector.AcceptAsync(socket, "c", user);
        Assert.Equal(WebSocketState.CloseSent, socket.State);
        Assert.Empty(_events);
        Assert.Equal(0, (await connector.GetDiagnosticsAsync()).MessagesReceived);
    }

    [Theory]
    [InlineData(null, "unverified")]
    [InlineData("test", null)]
    [InlineData("test", " ")]
    public async Task Socket_RequiresAuthenticatedIdentityAndUserIdBeforeUpgrade(string? authenticationType, string? userId)
    {
        using var connector = new WebSocketConnector(NullLogger<WebSocketConnector>.Instance);
        var identity = new ClaimsIdentity(authenticationType);
        if (userId != null) identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, userId));
        var http = new DefaultHttpContext { User = new ClaimsPrincipal(identity) };
        var controller = new WebSocketController(connector, NullLogger<WebSocketController>.Instance)
            { ControllerContext = new() { HttpContext = http } };
        await controller.Connect();
        Assert.Equal(StatusCodes.Status401Unauthorized, http.Response.StatusCode);
    }

    [Theory]
    [InlineData("https://other.test", 403)]
    [InlineData("http://local.test", 403)]
    [InlineData("https://local.test:8443", 403)]
    [InlineData("https://local.test/path", 403)]
    [InlineData("https://name@local.test", 403)]
    [InlineData("null", 403)]
    [InlineData("", 403)]
    [InlineData("https://LOCAL.test", 400)]
    [InlineData("https://local.test:443", 400)]
    [InlineData(null, 400)]
    [InlineData("https://local.test", 403, "https://local.test")]
    public async Task Socket_ChecksOriginBeforeUpgrade(string? origin, int expected, string? secondOrigin = null)
    {
        using var connector = new WebSocketConnector(NullLogger<WebSocketConnector>.Instance);
        var http = new DefaultHttpContext();
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("local.test");
        if (origin != null) http.Request.Headers.Origin = origin;
        if (secondOrigin != null) http.Request.Headers.Append("Origin", secondOrigin);
        http.User = new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "server-user")], "test"));
        var controller = new WebSocketController(connector, NullLogger<WebSocketController>.Instance)
            { ControllerContext = new() { HttpContext = http } };
        await controller.Connect();
        // 合法来源继续到协议检查，本单测未发起升级。
        Assert.Equal(expected, http.Response.StatusCode);
    }
}
