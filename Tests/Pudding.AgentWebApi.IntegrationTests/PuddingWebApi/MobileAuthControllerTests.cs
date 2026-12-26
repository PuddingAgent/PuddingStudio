using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using PuddingCode.Platform;
using PuddingCrypto;
using PuddingPlatform.Data;
using PuddingPlatform.Services.Mobile;
using PuddingPlatform.Services.Tasks;

namespace PuddingWebApiTests;

[TestClass, DoNotParallelize, TestCategory("Component.PuddingWebApi")]
public sealed class MobileAuthControllerTests
{
    private readonly Sm2KeyPairResult _pair = SmCryptoService.GenerateSm2KeyPair(false);
    private CustomWebApplicationFactory _factory = null!;
    private HttpClient _web = null!;
    private HttpClient _app = null!;
    private string _id = null!;
    private string _access = null!;
    private string _refresh = null!;

    private string Sign(string message, Sm2SignatureFormat format = Sm2SignatureFormat.Der) =>
        Convert.ToBase64String(SmCryptoService.Sm2Sign(Encoding.UTF8.GetBytes(message), _pair.PrivateKeyHex, format: format));

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    [TestInitialize]
    public async Task PairAsync()
    {
        _factory = new CustomWebApplicationFactory();
        _factory.UseLoopbackHttp();
        _web = _factory.CreateClient();
        _app = _factory.CreateClient();
        JwtHelper.SetBearerToken(_web);
        _factory.RegisterWorkspaceTestAdmin();
        await using var scope = _factory.Services.CreateAsyncScope();
        await WorkspaceTaskSchemaBootstrapper.EnsureCreatedAsync(scope.ServiceProvider.GetRequiredService<PlatformDbContext>());
        const string path = "/api/mobile/enrollments";
        var qr = await ReadAsync(await _web.PostAsync(path, null));
        var id = qr.GetProperty("enrollmentId").GetString();
        Assert.AreEqual("sm2", qr.GetProperty("keyAlgorithm").GetString());
        var route = path + "/" + id;
        var claim = await ReadAsync(await _app.PostAsJsonAsync(route + "/claim", new
        {
            platform = "ios", deviceName = "test", appVersion = "1", keyAlgorithm = "sm2",
            devicePublicKeyBase64 = Convert.ToBase64String(Convert.FromHexString(_pair.PublicKeyHex)),
            signatureBase64 = Sign(id + ":" + qr.GetProperty("challenge").GetString(), Sm2SignatureFormat.Raw)
        }));
        var status = await ReadAsync(await _web.GetAsync(route + "/web-status"));
        Assert.AreEqual(6, status.GetProperty("verificationCode").GetString()!.Length);
        Assert.AreEqual(claim.GetProperty("verificationCode").GetString(), status.GetProperty("verificationCode").GetString());
        Assert.AreEqual(claim.GetProperty("keyFingerprint").GetString(), status.GetProperty("keyFingerprint").GetString());
        (await _web.PostAsync(route + "/approve", null)).EnsureSuccessStatusCode();
        var poll = route + "/status?pollToken=" + claim.GetProperty("pollToken").GetString();
        var issued = await ReadAsync(await _app.GetAsync(poll));
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _app.GetAsync(poll)).StatusCode);
        _id = issued.GetProperty("deviceId").GetString()!;
        _access = issued.GetProperty("accessToken").GetString()!;
        _refresh = issued.GetProperty("refreshToken").GetString()!;
    }

    [TestCleanup]
    public void Close()
    {
        _app?.Dispose();
        _web?.Dispose();
        _factory?.Dispose();
    }

    private Dictionary<string, string> Headers(string method, string path, int offset = 0)
    {
        var ts = DateTime.UtcNow.AddMinutes(offset).ToString("O");
        return new()
        {
            ["Authorization"] = "Bearer " + _access, ["X-Device-Id"] = _id, ["X-Device-Timestamp"] = ts,
            ["X-Device-Signature"] = Sign($"{_id}:{ts}:{method}:{path}")
        };
    }

    private Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body = null, int offset = 0)
    {
        var req = new HttpRequestMessage(method, path);
        if (body != null) req.Content = JsonContent.Create(body);
        foreach (var field in Headers(method.Method, path, offset)) req.Headers.Add(field.Key, field.Value);
        return _app.SendAsync(req);
    }

    private Task<HttpResponseMessage> RefreshAsync(string token)
    {
        var ts = DateTime.UtcNow.ToString("O");
        return _app.PostAsJsonAsync("/api/mobile/auth/refresh", new
        {
            deviceId = _id, timestampUtc = ts, refreshToken = token, signatureBase64 = Sign($"{_id}:{ts}")
        });
    }

    [TestMethod]
    public async Task SignedRequestRotationReuseAndFamilyRevocation()
    {
        const string path = "/api/me/devices";
        var list = await ReadAsync(await SendAsync(HttpMethod.Get, path));
        Assert.AreEqual(_id, list[0].GetProperty("deviceId").GetString());
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Get, path, offset: -6)).StatusCode);
        var stripped = new HttpRequestMessage(HttpMethod.Get, path);
        stripped.Headers.Authorization = new("Bearer", _access);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _app.SendAsync(stripped)).StatusCode);
        var next = await ReadAsync(await RefreshAsync(_refresh));
        var rotated = next.GetProperty("refreshToken").GetString()!;
        _access = next.GetProperty("accessToken").GetString()!;
        Assert.AreNotEqual(_refresh, rotated);
        (await SendAsync(HttpMethod.Get, path)).EnsureSuccessStatusCode();
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await RefreshAsync(_refresh)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await RefreshAsync(rotated)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Get, path)).StatusCode);
    }

    [TestMethod]
    public async Task SameSignedRequestCannotBeReplayedAndRefreshRacesHaveOneWinner()
    {
        const string path = "/api/me/devices";
        var headers = Headers("GET", path);
        Task<HttpResponseMessage> Request()
        {
            var req = new HttpRequestMessage(HttpMethod.Get, path);
            foreach (var pair in headers) req.Headers.Add(pair.Key, pair.Value);
            return _app.SendAsync(req);
        }
        (await Request()).EnsureSuccessStatusCode();
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Request()).StatusCode);
        var attempts = await Task.WhenAll(RefreshAsync(_refresh), RefreshAsync(_refresh));
        Assert.AreEqual(1, attempts.Count(a => a.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, attempts.Count(a => a.StatusCode == HttpStatusCode.Unauthorized));
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Get, path)).StatusCode);
    }

    [TestMethod]
    public async Task AdminPolicyCanDisableQrAndControlEnrollment()
    {
        const string path = "/api/admin/mobile-policy";
        using var anonymous = _factory.CreateClient();
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(path)).StatusCode);
        (await _web.PutAsJsonAsync(path, new { qrLoginEnabled = false })).EnsureSuccessStatusCode();
        Assert.AreEqual(HttpStatusCode.Forbidden, (await anonymous.PostAsync("/api/auth/qr-login", null)).StatusCode);
        (await _web.PutAsJsonAsync(path, new { enabled = false })).EnsureSuccessStatusCode();
        Assert.AreEqual(HttpStatusCode.Forbidden, (await _web.PostAsync("/api/mobile/enrollments", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Get, "/api/me/devices")).StatusCode);
    }

    [TestMethod]
    public async Task QrOnlyOriginBrowserCanConsumeOnceAndRevocationBlocksRequests()
    {
        const string path = "/api/auth/qr-login";
        using var browser = _factory.CreateClient();
        var qr = await ReadAsync(await browser.PostAsync(path, null));
        var login = qr.GetProperty("loginId").GetString();
        var challenge = qr.GetProperty("challenge").GetString();
        var ts = DateTime.UtcNow.ToString("O");
        var url = path + "/" + login;
        var proof = new { deviceId = _id, timestampUtc = ts, signatureBase64 = Sign($"qr_login:{login}:{challenge}:{_id}:{ts}") };
        (await _app.PostAsJsonAsync(url + "/confirm", proof)).EnsureSuccessStatusCode();
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _app.GetAsync(url + "/status")).StatusCode);
        var confirmed = await ReadAsync(await browser.GetAsync(url + "/status"));
        Assert.IsTrue(confirmed.TryGetProperty("token", out _));
        Assert.IsFalse((await ReadAsync(await browser.GetAsync(url + "/status"))).TryGetProperty("token", out _));
        (await _web.DeleteAsync("/api/me/devices/" + _id)).EnsureSuccessStatusCode();
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await RefreshAsync(_refresh)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Get, "/api/me/devices")).StatusCode);
    }

    [TestMethod]
    public async Task SocketAnnouncesApprovalThenMutesResolvedAttention()
    {
        const string path = "/ws/mobile/attention";
        const string prefs = "/api/me/attention-preferences";
        var defaults = await ReadAsync(await SendAsync(HttpMethod.Get, prefs));
        Assert.AreEqual("muted", defaults.GetProperty("level").GetString());
        await ReadAsync(await SendAsync(HttpMethod.Put, prefs, new { level = "smart" }));
        Assert.AreEqual("smart", (await ReadAsync(await SendAsync(HttpMethod.Get, prefs))).GetProperty("level").GetString());
        (await SendAsync(HttpMethod.Post, "/api/me/presence/heartbeat",
            new { deviceId = _id, clientKind = "mobile_app", focusState = "focused" })).EnsureSuccessStatusCode();
        using var socket = new ClientWebSocket();
        foreach (var pair in Headers("GET", path)) socket.Options.SetRequestHeader(pair.Key, pair.Value);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(24));
        var ct = timeout.Token;
        await socket.ConnectAsync(new UriBuilder(_web.BaseAddress!) { Scheme = "ws", Path = path }.Uri, ct);
        await using var scope = _factory.Services.CreateAsyncScope();
        var events = scope.ServiceProvider.GetRequiredService<IConversationEventStore>();
        var requested = new NewConversationEvent("evt", "approval.requested", 1, "default", "turn", "cmd", "run",
            null, "a", null, null, JsonSerializer.SerializeToElement(new
            {
                actorId = "admin", approvalId = "a", toolName = "studio_turn_context", riskLevel = "high"
            }), AgentId: "agent");
        await events.AppendAsync("testsession", -1, [requested], EventWriteCondition.ForRun("run", 0), ct);
        async Task Receive(string type)
        {
            var bytes = new byte[8192];
            var frame = await socket.ReceiveAsync(bytes.AsMemory(), ct);
            var json = JsonSerializer.Deserialize<JsonElement>(bytes.AsSpan(0, frame.Count));
            Assert.AreEqual(type, json.GetProperty("eventType").GetString());
            Assert.AreEqual("default", json.GetProperty("workspaceId").GetString());
            Assert.AreEqual("a", json.GetProperty("payload").GetProperty("approvalId").GetString());
            Assert.IsTrue(json.TryGetProperty("eventId", out _));
        }
        await Receive("approval.requested");
        var inbox = await ReadAsync(await SendAsync(HttpMethod.Get, "/api/me/attention-inbox"));
        Assert.AreEqual(1, inbox.GetProperty("approvals").GetArrayLength());
        const string decide = "/api/sessions/testsession/decide";
        var body = new Dictionary<string, string> { ["approvalId"] = "a", ["decision"] = "approve", ["comment"] = "ok" };
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Post, decide, body)).StatusCode);
        body["deviceSignature"] = Sign(JsonSerializer.Serialize(body));
        (await SendAsync(HttpMethod.Post, decide, body)).EnsureSuccessStatusCode();
        await Receive("approval.resolved");
        await Receive("attention.resolved");
        var other = await _web.PostAsJsonAsync(decide, new { approvalId = "a", decision = "deny" }, ct);
        Assert.AreEqual(HttpStatusCode.Conflict, other.StatusCode);
        Assert.AreEqual("already_resolved", (await other.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("code").GetString());
    }
}
