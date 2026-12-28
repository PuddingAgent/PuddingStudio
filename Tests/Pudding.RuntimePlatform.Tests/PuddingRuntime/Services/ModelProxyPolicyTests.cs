using System.Net;
using System.Net.Sockets;
using PuddingCode.Diagnostics;
using PuddingCode.Security;

namespace PuddingRuntimeTests.Services;

[TestClass]
public sealed class ModelProxyPolicyTests
{
    private static readonly Uri Service = new("https://api.deepseek.com/v1/responses");
    private static readonly Uri LocalProxy = new("http://127.0.0.1:7897");
    private static readonly IPAddress Synthetic = IPAddress.Parse("198.18.1.44");
    private static readonly OutboundUrlSafetyPolicy Model = OutboundUrlSafetyPolicy.ModelApi;

    [TestMethod]
    public void SyntheticAddressesAreNeverDirectTargets()
    {
        foreach (var policy in new[] { Model, OutboundUrlSafetyPolicy.Public,
                     OutboundUrlSafetyPolicy.HomeAssistant, OutboundUrlSafetyPolicy.SkillDownload })
        {
            Assert.IsFalse(policy.AllowsAddress(Synthetic));
            Assert.IsFalse(policy.Allows(new Uri("https://198.19.2.3/")));
            Assert.IsFalse(policy.AllowsAddress(Synthetic.MapToIPv6()));
            Assert.AreEqual(policy == Model, policy.CanDelegateFakeIpResolution(Service, LocalProxy, [Synthetic]));
        }
        Assert.IsTrue(Model.CanDelegateFakeIpResolution(new("https://API.DEEPSEEK.COM/user/balance"),
            new("http://[::1]:7897"), [Synthetic, IPAddress.Parse("198.19.0.1")]));
        Assert.IsFalse(Model.CanDelegateFakeIpResolution(Service, LocalProxy, []));
        foreach (var other in new[] { "10.0.0.1", "127.0.0.1", "::1", "169.254.169.254", "1.1.1.1", "::ffff:127.0.0.1" })
            Assert.IsFalse(Model.CanDelegateFakeIpResolution(Service, LocalProxy, [Synthetic, IPAddress.Parse(other)]));
    }

    [TestMethod]
    [DataRow("http://api.deepseek.com")]
    [DataRow("https://api.deepseek.com:8443")]
    [DataRow("https://api.deepseek.com.other.example")]
    [DataRow("https://api.deepseek.com@other.example")]
    [DataRow("https://user@api.deepseek.com")]
    [DataRow("https://198.18.1.44")]
    [DataRow("https://other.example")]
    public void OnlyOfficialHttpsOriginCanDelegate(string url) =>
        Assert.IsFalse(Model.CanDelegateFakeIpResolution(new Uri(url), LocalProxy, [Synthetic]));

    [TestMethod]
    [DataRow("http://10.0.0.2:7897")]
    [DataRow("http://proxy.example:7897")]
    [DataRow("http://127.0.0.1:8200")]
    [DataRow("http://127.0.0.1:8199")]
    [DataRow("socks5://127.0.0.1:7897")]
    public void OnlyAnExplicitLoopbackHttpProxyCanDelegate(string url) =>
        Assert.IsFalse(Model.CanDelegateFakeIpResolution(Service, new Uri(url), [Synthetic]));

    [TestMethod]
    public async Task DisabledProxyAndCallerSuppliedTunnelAreRejectedBeforeNetwork()
    {
        using var transport = new SocketsHttpHandler { UseProxy = false, Proxy = new WebProxy(LocalProxy) };
        using var client = new HttpClient(Model.CreateHandler(transport));
        Assert.IsFalse(transport.UseProxy);
        var ex = await Assert.ThrowsExactlyAsync<OutboundAddressBlockedException>(
            () => client.GetAsync("https://198.18.1.44/"));
        var cause = LlmFailureClassifier.Default.Classify(ex, new DiagnosticContext());
        Assert.AreEqual(DiagnosticCauseCode.OutboundAddressBlocked, cause.Code);
        Assert.IsFalse(cause.Retryable);
        using var request = new HttpRequestMessage(HttpMethod.Connect, Service);
        request.Headers.Host = "api.deepseek.com:443";
        await Assert.ThrowsExactlyAsync<OutboundAddressBlockedException>(() => client.SendAsync(request));
    }

    [TestMethod]
    public async Task HttpsUsesConfiguredLocalProxyAndKeepsOriginalAuthority()
    {
        // Use a public IP literal to avoid external DNS. The loopback listener ends the tunnel before TLS.
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var proxy = new WebProxy(new Uri("http://" + server.LocalEndpoint));
        using var client = new HttpClient(Model.CreateHandler(new SocketsHttpHandler { Proxy = proxy }));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var send = client.GetAsync("https://1.1.1.1/", stop.Token);
        using var connection = await server.AcceptTcpClientAsync(stop.Token);
        await using var stream = connection.GetStream();
        using var reader = new StreamReader(stream);
        Assert.AreEqual("CONNECT 1.1.1.1:443 HTTP/1.1", await reader.ReadLineAsync(stop.Token));
        await stream.WriteAsync("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\n\r\n"u8.ToArray(), stop.Token);
        var error = await Assert.ThrowsAsync<HttpRequestException>(async () => { using var result = await send; });
        Assert.AreEqual(HttpStatusCode.Forbidden, error.StatusCode);
    }
}
