using System.Net;
using System.Net.Sockets;
using System.Text;
using PuddingCode.Diagnostics;
using PuddingCode.Security;
using PuddingRuntime.Services;
using static PuddingCode.Security.OutboundUrlSafetyPolicy;

namespace PuddingRuntimeTests.Services;

[TestClass]
[TestCategory("Component.PuddingRuntime")]
public sealed class ModelProxyPolicyTests
{
    private static readonly Uri Service = new("https://api.moonshot.cn/v1");
    private static readonly Uri LocalProxy = new("http://127.0.0.1:7897");
    private static readonly OutboundUrlSafetyPolicy[] AllPolicies =
        [ModelApiPublic, ModelApiPrivate, ModelApiLocal, Public, PublicHttps, SkillDownload, HomeAssistant];

    private static OutboundPolicyRuntime Runtime(params string[] answers) => new()
    {
        DnsResolver = (_, _) => ValueTask.FromResult(answers.Select(IPAddress.Parse).ToArray()),
        LocalUnicastAddresses = () => new HashSet<IPAddress>
        {
            IPAddress.Parse("192.168.1.50"), IPAddress.Parse("198.18.0.1"), IPAddress.Parse("fd12:3456::1")
        },
        LocalReservedPorts = () => new HashSet<int> { 8080 },
        TunIpv6Prefixes = () => [(IPAddress.Parse("fd12:3456::1"), 64)],
    };

    private static async Task<OutboundAddressBlockedException> Blocked(OutboundUrlSafetyPolicy policy,
        Uri target, string rule, string path, Uri? proxy = null)
    {
        var error = await Assert.ThrowsExactlyAsync<OutboundAddressBlockedException>(
            () => policy.ResolveConnectionAsync(target, proxy).AsTask());
        Assert.AreEqual(rule, error.RuleCode);
        Assert.AreEqual(path, error.RoutingPath);
        Assert.AreEqual(policy.PolicyName, error.PolicyName);
        Assert.IsFalse(string.IsNullOrWhiteSpace(error.RemediationHint));
        return error;
    }

    [TestMethod]
    public async Task T01_T12_DirectAndRotatingPublicExitsPinOneAnswerPerConnection()
    {
        var next = new Queue<string>(["47.95.1.10", "104.21.10.2", "172.67.1.9"]);
        var model = ModelApiPublic.WithRuntime(Runtime() with
        {
            DnsResolver = (_, _) => ValueTask.FromResult<IPAddress[]>([IPAddress.Parse(next.Dequeue())])
        });
        var router = new Uri("https://fastrouter.example/v1");
        foreach (var url in new[] { Service, router, router })
        {
            var expected = next.Peek();
            var plan = await model.ResolveConnectionAsync(url);
            Assert.AreEqual("direct", plan.RoutingPath);
            Assert.AreEqual(expected, plan.Addresses.Single().ToString());
        }
        Assert.IsEmpty(next);
    }

    [TestMethod]
    [DataRow("127.0.0.1")]
    [DataRow("::ffff:127.0.0.1")]
    public async Task T02_T03_T04_LiteralAndDnsCheckLoopbackAndInterfaces(string answer)
    {
        foreach (var policy in new[] { ModelApiPublic, Public, PublicHttps })
        {
            var model = policy.WithRuntime(Runtime(answer));
            foreach (var name in new[] { "localhost", "sub.localhost.", "127.0.0.1", "[::1]", "[::ffff:127.0.0.1]" })
                await Blocked(model, new Uri($"https://{name}/"), "loopback_blocked", "url_preflight");
            var error = await Blocked(model, Service, "loopback_blocked", "direct");
            Assert.AreEqual("127.0.0.1", error.ResolvedAddresses.Single());
        }
        foreach (var policy in AllPolicies)
            await Blocked(policy.WithRuntime(Runtime("192.168.1.50")), Service, "local_nic_blocked", "direct");
    }

    [TestMethod]
    [DataRow("https://api.moonshot.cn/v1", "api.moonshot.cn:443")]
    [DataRow("https://fastrouter.example:8443/v1", "fastrouter.example:8443")]
    [DataRow("https://api.deepseek.com/user/balance", "api.deepseek.com:443")]
    public async Task T05_HttpConnectPreservesAuthorityEvenWhenTargetDnsFails(string url, string authority)
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var model = ModelApi.WithRuntime(Runtime() with
        {
            DnsResolver = (_, _) => throw new SocketException((int)SocketError.HostNotFound)
        });
        using var client = new HttpClient(model.CreateHandler(new SocketsHttpHandler
        {
            Proxy = new WebProxy("http://" + server.LocalEndpoint)
        }));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var send = client.GetAsync(url, stop.Token);
        using var connection = await server.AcceptTcpClientAsync(stop.Token);
        await using var stream = connection.GetStream();
        using var reader = new StreamReader(stream);
        Assert.AreEqual($"CONNECT {authority} HTTP/1.1", await reader.ReadLineAsync(stop.Token));
        await stream.WriteAsync("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\n\r\n"u8.ToArray(), stop.Token);
        var error = await Assert.ThrowsAsync<HttpRequestException>(async () => { using var result = await send; });
        Assert.AreEqual(HttpStatusCode.Forbidden, error.StatusCode);
    }

    [TestMethod]
    [DataRow("http://192.168.1.2:7890", "http_proxy")]
    [DataRow("https://proxy.corp:3128", "http_proxy")]
    [DataRow("http://proxy.corp:3128", "http_proxy")]
    [DataRow("socks4://127.0.0.1:7897", "socks_proxy")]
    [DataRow("socks4a://127.0.0.1:7897", "socks_proxy")]
    [DataRow("socks5://[::1]:7897", "socks_proxy")]
    public async Task T06_ResolvesOnlyProxyHost(string endpoint, string path)
    {
        var proxy = new Uri(endpoint);
        var model = ModelApiPublic.WithRuntime(Runtime() with
        {
            DnsResolver = (host, _) =>
            {
                Assert.AreEqual("proxy.corp", host);
                return ValueTask.FromResult<IPAddress[]>([IPAddress.Parse("10.0.0.2")]);
            }
        });
        var plan = await model.ResolveConnectionAsync(Service, proxy);
        Assert.AreEqual(path, plan.RoutingPath);
        Assert.AreEqual(proxy.IdnHost == "proxy.corp" ? "10.0.0.2" : proxy.IdnHost, plan.Addresses.Single().ToString());
    }

    [TestMethod]
    public async Task T06_Socks5ForwardsTheDomain()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var model = ModelApiPublic.WithRuntime(Runtime() with
        {
            DnsResolver = (_, _) => throw new AssertFailedException("目标域名应由代理解析")
        });
        using var client = new HttpClient(model.CreateHandler(new SocketsHttpHandler
        {
            Proxy = new WebProxy("socks5://" + server.LocalEndpoint)
        }));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var send = client.GetAsync(Service, stop.Token);
        using var connection = await server.AcceptTcpClientAsync(stop.Token);
        await using var stream = connection.GetStream();
        var greeting = new byte[3];
        await stream.ReadExactlyAsync(greeting, stop.Token);
        CollectionAssert.AreEqual(new byte[] { 5, 1, 0 }, greeting);
        await stream.WriteAsync(new byte[] { 5, 0 }, stop.Token);
        var header = new byte[5];
        await stream.ReadExactlyAsync(header, stop.Token);
        Assert.AreEqual(3, header[3]); // SOCKS5 ATYP=DOMAINNAME
        var name = new byte[header[4]];
        await stream.ReadExactlyAsync(name, stop.Token);
        Assert.AreEqual(Service.IdnHost, Encoding.ASCII.GetString(name));
        await stream.WriteAsync(new byte[] { 5, 2, 0, 1, 0, 0, 0, 0, 0, 0 }, stop.Token);
        await Assert.ThrowsAsync<HttpRequestException>(() => send);
    }

    [TestMethod]
    [DataRow("http://127.0.0.1:8200")]
    [DataRow("http://127.0.0.1:8199")]
    [DataRow("http://127.0.0.1:10596")]
    [DataRow("http://127.0.0.1:8080")]
    [DataRow("http://169.254.169.254:7897")]
    [DataRow("http://metadata.google.internal:7897")]
    [DataRow("ftp://proxy.corp:8000")]
    public async Task T07_BadProxyRejectedInRequestGuard(string endpoint)
    {
        var model = ModelApiPublic.WithRuntime(Runtime());
        using var client = new HttpClient(model.CreateHandler(new SocketsHttpHandler { Proxy = new WebProxy(endpoint) }));
        var error = await Assert.ThrowsExactlyAsync<OutboundAddressBlockedException>(() => client.GetAsync(Service));
        Assert.AreEqual("proxy_endpoint_blocked", error.RuleCode);
        Assert.AreEqual("http_proxy", error.RoutingPath);
    }

    [TestMethod]
    [DataRow("https://127.0.0.1/v1", "loopback_blocked")]
    [DataRow("https://169.254.169.254/", "cloud_metadata_blocked")]
    [DataRow("https://10.0.0.1/", "private_network_blocked")]
    [DataRow("https://198.18.1.44/", "fake_ip_literal_blocked")]
    [DataRow("https://[fd12:3456::2]/", "fake_ip_literal_blocked")]
    [DataRow("http://api.moonshot.cn/v1", "https_required")]
    [DataRow("https://user@example.org", "userinfo_forbidden")]
    [DataRow("https://example.org:0/", "invalid_port")]
    [DataRow("ftp://example.org", "invalid_scheme")]
    public async Task T08_T11_PreflightProtectsProxyAndDirect(string url, string rule)
    {
        var model = ModelApiPublic.WithRuntime(Runtime("198.18.1.44"));
        foreach (var proxy in new Uri?[] { null, LocalProxy })
            await Blocked(model, new Uri(url), rule, "url_preflight", proxy);
    }

    [TestMethod]
    [DataRow("198.18.1.44")]
    [DataRow("198.19.0.12")]
    [DataRow("fd12:3456::9")]
    public async Task T09_OnlyPublicModelAndSkillsAllowHttpsTun(string answer)
    {
        foreach (var policy in new[] { ModelApiPublic, SkillDownload })
        {
            var plan = await policy.WithRuntime(Runtime(answer)).ResolveConnectionAsync(Service);
            Assert.AreEqual("tun_fake_ip", plan.RoutingPath);
            Assert.AreEqual(answer, plan.Addresses.Single().ToString());
        }
        foreach (var policy in new[] { Public, PublicHttps, HomeAssistant, ModelApiLocal, ModelApiPrivate })
            await Blocked(policy.WithRuntime(Runtime(answer)), Service, "fake_ip_not_allowed", "tun_fake_ip");
        await Blocked(ModelApiPublic.WithRuntime(Runtime("fd12:3457::9")), Service, "private_network_blocked", "direct");
    }

    [TestMethod]
    [DataRow("127.0.0.1", "fake_ip_not_allowed")]
    [DataRow("10.0.0.1", "fake_ip_not_allowed")]
    [DataRow("47.95.1.10", "fake_ip_not_allowed")]
    [DataRow("169.254.169.254", "fake_ip_not_allowed")]
    [DataRow("198.18.0.1", "local_nic_blocked")]
    [DataRow("fd12:3456::1", "local_nic_blocked")]
    public async Task T10_TunRejectsMixedAnswersAndSelf(string address, string rule)
    {
        var policy = ModelApiPublic.WithRuntime(Runtime("198.18.1.44", address));
        await Blocked(policy, Service, rule, "tun_fake_ip");
    }

    [TestMethod]
    [DataRow("10.0.0.5")]
    [DataRow("100.64.1.20")]
    public async Task T13_PrivateExitRequiresExplicitPermission(string answer)
    {
        var runtime = Runtime(answer);
        await Blocked(ModelApiPublic.WithRuntime(runtime), Service, "private_network_blocked", "direct");
        var direct = await ModelApiPrivate.WithRuntime(runtime).ResolveConnectionAsync(Service, LocalProxy);
        Assert.AreEqual(answer, direct.Addresses.Single().ToString());
        var trusted = runtime with
        {
            TrustedProxyCidrs = [(IPAddress.Parse("100.64.0.0"), 10), (IPAddress.Parse("10.0.0.0"), 8)]
        };
        var model = ModelApiPublic.WithRuntime(trusted);
        var exit = await model.ResolveConnectionAsync(Service);
        Assert.AreEqual("proxy_exit_ip", exit.RoutingPath);
        Assert.AreEqual(answer, exit.Addresses.Single().ToString());
        await Blocked(model, new Uri($"https://{answer}/"), "private_network_blocked", "url_preflight");
        await Blocked(SkillDownload.WithRuntime(trusted), Service, "private_network_blocked", "direct");
        await Blocked(PublicHttps.WithRuntime(trusted), Service, "private_network_blocked", "direct", LocalProxy);
    }

    [TestMethod]
    public async Task PublicHttps_UsesOnlyValidatedPublicAnswersForTheImageHost()
    {
        var target = new Uri("https://images.example/cat.png");
        var policy = PublicHttps.WithRuntime(Runtime("47.95.1.10", "104.21.10.2"));
        var plan = await policy.ResolveConnectionAsync(target, LocalProxy);
        Assert.AreEqual("direct", plan.RoutingPath);
        CollectionAssert.AreEqual(new[] { IPAddress.Parse("47.95.1.10"), IPAddress.Parse("104.21.10.2") },
            plan.Addresses);
    }

    [TestMethod]
    public async Task PublicHttps_RejectsMixedDnsAnswersEvenWithAPublicAddressFirst()
    {
        var policy = PublicHttps.WithRuntime(Runtime("47.95.1.10", "10.0.0.5"));
        await Blocked(policy, new Uri("https://images.example/cat.png"), "private_network_blocked", "direct");
    }

    [TestMethod]
    [DataRow("169.254.169.254")]
    [DataRow("100.100.100.200")]
    [DataRow("168.63.129.16")]
    [DataRow("fd00:ec2::254")]
    [DataRow("::ffff:100.100.100.200")]
    public async Task T14_MetadataBlockedOnAllPaths(string answer)
    {
        var runtime = Runtime(answer) with
        {
            TrustedProxyCidrs = [(IPAddress.Parse("100.64.0.0"), 10)],
            TunIpv6Prefixes = () => [(IPAddress.Parse("fd00:ec2::"), 64)]
        };
        var host = answer.Contains(':') ? $"[{answer}]" : answer;
        foreach (var policy in AllPolicies)
        {
            var model = policy.WithRuntime(runtime);
            await Blocked(model, new Uri($"http://{host}/"), "cloud_metadata_blocked", "url_preflight", LocalProxy);
            var error = await Assert.ThrowsExactlyAsync<OutboundAddressBlockedException>(
                () => model.ResolveConnectionAsync(Service).AsTask());
            Assert.AreEqual("cloud_metadata_blocked", error.RuleCode);
        }
        await Blocked(ModelApiPublic.WithRuntime(runtime), Service, "proxy_endpoint_blocked",
            "http_proxy", new Uri("http://proxy.corp:3128"));
    }

    [TestMethod]
    [DataRow("metadata.google.internal")]
    [DataRow("METADATA.GOOG.")]
    [DataRow("instance-data")]
    [DataRow("metadata.tencentyun.com")]
    public async Task T14_MetadataNamesNeverReachDns(string host)
    {
        foreach (var policy in AllPolicies)
            await Blocked(policy.WithRuntime(Runtime()), new Uri($"https://{host}/"),
                "cloud_metadata_blocked", "url_preflight", LocalProxy);
    }

    [TestMethod]
    public async Task T15_Public8080WorksEvenIfLocalCoreUses8080()
    {
        var service = new Uri("https://custom-proxy.example:8080/v1");
        var model = ModelApiPublic.WithRuntime(Runtime("47.95.1.10"));
        Assert.AreEqual("direct", (await model.ResolveConnectionAsync(service)).RoutingPath);
        Assert.AreEqual("http_proxy", (await model.ResolveConnectionAsync(service, LocalProxy)).RoutingPath);
        Assert.AreEqual("tun_fake_ip",
            (await model.WithRuntime(Runtime("198.19.0.12")).ResolveConnectionAsync(service)).RoutingPath);
    }

    [TestMethod]
    public async Task T16_LocalAndPrivateModelsAlwaysBypassProxy()
    {
        foreach (var policy in new[] { ModelApiLocal, ModelApiPrivate })
        {
            using var transport = new SocketsHttpHandler { UseProxy = true, Proxy = new WebProxy(LocalProxy) };
            using var handler = policy.CreateHandler(transport);
            Assert.IsFalse(transport.UseProxy);
        }
        var model = ModelApiLocal.WithRuntime(Runtime("127.0.0.1"));
        foreach (var url in new[] { "http://127.0.0.1:11434/v1", "http://localhost:1234/v1", "http://[::1]:1234" })
        {
            var plan = await model.ResolveConnectionAsync(new Uri(url), LocalProxy);
            Assert.AreEqual("direct", plan.RoutingPath);
            Assert.IsTrue(IPAddress.IsLoopback(plan.Addresses.Single()));
        }
    }

    [TestMethod]
    [DataRow(8199)]
    [DataRow(8200)]
    [DataRow(10596)]
    [DataRow(8080)]
    public async Task T17_LocalManagementPortsAlwaysBlocked(int port)
    {
        var model = ModelApiLocal.WithRuntime(Runtime("127.0.0.1"));
        foreach (var name in new[] { "localhost", "127.0.0.1", "[::1]", "192.168.1.50" })
            await Blocked(model, new Uri($"http://{name}:{port}/"), "reserved_management_port", "url_preflight");
        if (port == 8080)
            await Blocked(model, new Uri($"http://gateway.example:{port}/"), "reserved_management_port", "direct");
    }

    [TestMethod]
    public async Task T18_SafeEvidenceReachesRuntimeActivity()
    {
        var model = ModelApiPublic.WithRuntime(Runtime("100.100.100.200"));
        var error = await Blocked(model, Service, "proxy_endpoint_blocked", "http_proxy",
            new Uri("http://alice:s3cr3t@127.0.0.1:8200/hidden?key=hidden"));
        Assert.AreEqual("http://127.0.0.1:8200", error.ProxyEndpoint);
        Assert.AreEqual("api.moonshot.cn", error.TargetHost);
        Assert.AreEqual(443, error.TargetPort);
        var dns = await Blocked(model, Service, "proxy_endpoint_blocked", "http_proxy",
            new Uri("http://alice:s3cr3t@proxy.corp:3128/hidden?key=hidden"));
        var cause = LlmFailureDiagnostics.Classify(new HttpRequestException("connect", dns), null);
        var metadata = LlmFailureDiagnostics.MergeInto(null, cause);
        Assert.AreEqual("local.outbound_address_blocked", metadata["cause_code"]);
        Assert.AreEqual("proxy_endpoint_blocked", metadata["outbound_rule"]);
        Assert.AreEqual("model_api_public", metadata["outbound_policy"]);
        Assert.AreEqual("http_proxy", metadata["outbound_path"]);
        Assert.AreEqual("100.100.100.200", metadata["outbound_resolved_ips"]);
        Assert.AreEqual("http://proxy.corp:3128", metadata["outbound_proxy"]);
        Assert.AreEqual(dns.RemediationHint, metadata["cause_remediation"]);
    }

    [TestMethod]
    public async Task T03_DirectConnectCallbackChecksEveryAnswerOnce()
    {
        var lookups = 0;
        var model = ModelApiPublic.WithRuntime(Runtime() with
        {
            DnsResolver = (host, _) =>
            {
                Assert.AreEqual(Service.IdnHost, host);
                Interlocked.Increment(ref lookups);
                return ValueTask.FromResult<IPAddress[]>([IPAddress.Parse("47.95.1.10"), IPAddress.Loopback]);
            }
        });
        using var client = new HttpClient(model.CreateHandler(new SocketsHttpHandler { UseProxy = false }));
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(Service));
        var cause = LlmFailureDiagnostics.Classify(error, null);
        Assert.AreEqual(1, lookups);
        Assert.AreEqual("loopback_blocked", cause.Evidence["outbound_rule"]);
        Assert.AreEqual("47.95.1.10,127.0.0.1", cause.Evidence["outbound_resolved_ips"]);
    }

    [TestMethod]
    public async Task T07_TunnelRejectsProxyChangeBeforeConnecting()
    {
        var model = ModelApiPublic.WithRuntime(Runtime());
        using var client = new HttpClient(model.CreateHandler(new SocketsHttpHandler { Proxy = new ChangedProxy() }));
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(Service));
        var cause = LlmFailureDiagnostics.Classify(error, null);
        Assert.AreEqual("proxy_tunnel_mismatch", cause.Evidence["outbound_rule"]);
    }

    private sealed class ChangedProxy : IWebProxy
    {
        public ICredentials? Credentials { get; set; }
        public bool IsBypassed(Uri host) => false;
        // 内部 CONNECT 只携带原始 authority，没有业务请求的 /v1 路径。
        public Uri GetProxy(Uri destination) => destination.AbsolutePath == "/v1"
            ? new Uri("http://first.example:7897") : new Uri("http://second.example:7897");
    }

    [TestMethod]
    public async Task EmptyDnsAndNonRoutableAnswersRemainBlocked()
    {
        await Blocked(ModelApiPublic.WithRuntime(Runtime()), Service, "dns_empty", "direct");
        foreach (var ip in new[] { "0.0.0.0", "169.254.1.1", "224.0.0.1", "240.0.0.1", "::", "fe80::1", "ff02::1" })
        {
            var runtime = Runtime(ip);
            await Blocked(ModelApiLocal.WithRuntime(runtime), Service, "link_local_blocked", "direct");
            await Blocked(ModelApiPublic.WithRuntime(runtime), Service, "proxy_endpoint_blocked",
                "socks_proxy", new Uri("socks5://proxy.corp:1080"));
        }
    }

    [TestMethod]
    public void FakeIpLiteralsRemainForbiddenForAllProfiles()
    {
        foreach (var policy in AllPolicies)
        {
            var model = policy.WithRuntime(Runtime());
            Assert.IsFalse(model.AllowsAddress(IPAddress.Parse("198.18.1.44")));
            Assert.IsFalse(model.AllowsAddress(IPAddress.Parse("::ffff:198.18.1.44")));
            Assert.IsFalse(model.Allows(new Uri("https://198.19.2.3/")));
        }
    }

    [TestMethod]
    public async Task DisabledProxyAndCallerSuppliedTunnelAreRejectedBeforeNetwork()
    {
        using var transport = new SocketsHttpHandler { UseProxy = false, Proxy = new WebProxy(LocalProxy) };
        using var client = new HttpClient(ModelApi.WithRuntime(Runtime()).CreateHandler(transport));
        Assert.IsFalse(transport.UseProxy);
        var ex = await Assert.ThrowsExactlyAsync<OutboundAddressBlockedException>(
            () => client.GetAsync("https://198.18.1.44/"));
        var cause = LlmFailureClassifier.Default.Classify(ex, new DiagnosticContext());
        Assert.AreEqual(DiagnosticCauseCode.OutboundAddressBlocked, cause.Code);
        Assert.IsFalse(cause.Retryable);
        using var request = new HttpRequestMessage(HttpMethod.Connect, Service);
        request.Headers.Host = "api.moonshot.cn:443";
        var denied = await Assert.ThrowsExactlyAsync<OutboundAddressBlockedException>(() => client.SendAsync(request));
        Assert.AreEqual("caller_connect_forbidden", denied.RuleCode);
    }
}
