using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using PuddingPlatform.Data.Entities;
using PuddingCode.Tasks;
using PuddingCode.Abstractions;
using PuddingAgentRuntimeBridge;
using PuddingHost.Services;
using PuddingRuntime.Services.Tools;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using PuddingCode.Configuration;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCrypto;
using PuddingPlatform.Data;
using PuddingPlatform.Services.Mobile;
using PuddingPlatform.Services.Tasks;

namespace PuddingWebApiTests;

[TestClass, DoNotParallelize, TestCategory("Component.PuddingWebApi")]
public sealed class MobileAuthControllerTests
{
    private readonly Sm2KeyPairResult _pair = SmCryptoService.GenerateSm2KeyPair(false);
    private X509Certificate2 _certificate = null!;
    private Uri _origin = null!;

    private HttpClient Client() => new(new HttpClientHandler
    {
        UseProxy = false, AllowAutoRedirect = false,
        ServerCertificateCustomValidationCallback = (_, cert, _, _) => _certificate.Equals(cert)
    }) { BaseAddress = _origin };

    private ClientWebSocket Socket()
    {
        var socket = new ClientWebSocket();
        socket.Options.RemoteCertificateValidationCallback = (_, cert, _, _) => _certificate.Equals(cert);
        foreach (var field in Headers("GET", "/ws/mobile/attention"))
            socket.Options.SetRequestHeader(field.Key, field.Value);
        return socket;
    }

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
        using var key = RSA.Create(2048);
        var cert = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var generated = cert.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        // Schannel requires a key container. Do not install the test certificate in a trust store.
        _certificate = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null);
        _factory.UseLoopbackHttps(_certificate);
        var addresses = _factory.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;
        _origin = addresses.Select(x => new Uri(x)).Single(x => x.IsLoopback && x.Scheme == "https");
        _web = Client();
        _app = Client();
        JwtHelper.SetBearerToken(_web);
        _factory.RegisterWorkspaceTestAdmin();
        await using var scope = _factory.Services.CreateAsyncScope();
        await WorkspaceTaskSchemaBootstrapper.EnsureCreatedAsync(scope.ServiceProvider.GetRequiredService<PlatformDbContext>());
        const string path = "/api/mobile/enrollments";
        using var forwarded = new HttpRequestMessage(HttpMethod.Post, path);
        forwarded.Headers.Add("X-Forwarded-Proto", "https");
        forwarded.Headers.Add("X-Forwarded-Host", "pudding.morenote.top");
        var qr = await ReadAsync(await _web.SendAsync(forwarded));
        Assert.AreEqual("https://pudding.morenote.top", qr.GetProperty("server").GetString());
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
        Assert.AreEqual(id, status.GetProperty("enrollmentId").GetString());
        var fingerprint = BitConverter.ToString(SmCryptoService.Sm3Hash(Convert.FromHexString(_pair.PublicKeyHex)), 0, 8).Replace('-', ':');
        Assert.AreEqual(fingerprint, claim.GetProperty("keyFingerprint").GetString());
        Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(status.GetProperty("verificationCode").GetString()!, "^[0-9]{6}$"));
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
        _certificate?.Dispose();
    }

    private Dictionary<string, string> Headers(string method, string path, int offset = 0)
    {
        var ts = DateTime.UtcNow.AddMinutes(offset).ToString("yyyy-MM-ddTHH:mm:ss.ffffffZ");
        return new()
        {
            ["Authorization"] = "Bearer " + _access, ["X-Device-Id"] = _id, ["X-Device-Timestamp"] = ts,
            ["X-Device-Key-Algorithm"] = "sm2",
            ["X-Device-Signature"] = Sign($"{_id}:{ts}:{method}:{path}", Sm2SignatureFormat.Raw)
        };
    }

    private Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body = null, int offset = 0)
    {
        var req = new HttpRequestMessage(method, path);
        if (body != null) req.Content = JsonContent.Create(body);
        var signingPath = path.Split('?', 2)[0];
        foreach (var field in Headers(method.Method, signingPath, offset)) req.Headers.Add(field.Key, field.Value);
        return _app.SendAsync(req);
    }

    private Task<HttpResponseMessage> RefreshAsync(string token)
    {
        var ts = DateTime.UtcNow.ToString("O");
        return _app.PostAsJsonAsync("/api/mobile/auth/refresh", new
        {
            deviceId = _id, keyAlgorithm = "sm2", timestampUtc = ts, refreshToken = token, signatureBase64 = Sign($"{_id}:{ts}")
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

    private async Task SetLoginAsync(bool enabled, string? deviceId = null)
    {
        var updated = await ReadAsync(await _web.PutAsJsonAsync(
            $"/api/me/devices/{deviceId ?? _id}/qr-login", new { enabled }));
        Assert.AreEqual(enabled, updated.GetProperty("qrLoginEnabled").GetBoolean());
    }

    [TestMethod]
    public async Task PairingDoesNotEnableLoginAndMobileCannotOptItselfIn()
    {
        const string path = "/api/auth/qr-login";
        var setting = $"/api/me/devices/{_id}/qr-login";
        using var browser = Client();
        var list = await ReadAsync(await _web.GetAsync("/api/me/devices"));
        Assert.IsFalse(list[0].GetProperty("qrLoginEnabled").GetBoolean());
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await browser.PutAsJsonAsync(setting, new { enabled = true })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Put, setting, new { enabled = true })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await _web.PutAsJsonAsync(setting, new { })).StatusCode);
        var denied = await browser.PostAsync(path, null);
        Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.IsFalse(denied.Headers.Contains("Set-Cookie"));
        Assert.AreEqual("qr_login_disabled", (await denied.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        await SetLoginAsync(true);
        var qr = await ReadAsync(await browser.PostAsync(path, null));
        var loginId = qr.GetProperty("loginId").GetString();
        await SetLoginAsync(false);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await browser.PostAsync(path, null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await browser.GetAsync($"{path}/{loginId}/status")).StatusCode);
        await SetLoginAsync(true);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Get, $"{path}/{loginId}/status")).StatusCode);
        (await _web.DeleteAsync("/api/me/devices/" + _id)).EnsureSuccessStatusCode();
        Assert.AreEqual(HttpStatusCode.NotFound, (await _web.PutAsJsonAsync(setting, new { enabled = true })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await browser.PostAsync(path, null)).StatusCode);
    }

    [TestMethod]
    public async Task OtherEnabledPhoneNeverGrantsThisDeviceLoginOrResurrectsAnOldConfirmation()
    {
        using var browser = Client();
        const string path = "/api/auth/qr-login";
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        // A distinct binding on the same account has a separate opt-in.
        var other = SmCryptoService.GenerateSm2KeyPair(false);
        var key = Convert.ToBase64String(Convert.FromHexString(other.PublicKeyHex));
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO mobile_devices(device_id,user_id,device_name,platform,key_algorithm,device_public_key_b64,key_fingerprint,status,created_at_utc)
            SELECT 'other',user_id,'Other','android','sm2',{key},'other','active',{DateTimeOffset.UtcNow}
            FROM mobile_devices WHERE device_id={_id}
            """);
        await SetLoginAsync(true, "other");
        var qr = await ReadAsync(await browser.PostAsync(path, null));
        var id = qr.GetProperty("loginId").GetString();
        var ts = DateTime.UtcNow.ToString("O");
        var proof = new { deviceId = _id, timestampUtc = ts, signatureBase64 = Sign($"qr_login:{id}:{qr.GetProperty("challenge").GetString()}:{_id}:{ts}") };
        Assert.AreEqual(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Get, $"{path}/{id}/status")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Post, $"{path}/{id}/confirm", proof)).StatusCode);
        await SetLoginAsync(true);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Post, $"{path}/{id}/confirm", proof)).StatusCode);
        var fresh = await ReadAsync(await browser.PostAsync(path, null));
        var login = fresh.GetProperty("loginId").GetString();
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Post, $"{path}/{login}/confirm", proof)).StatusCode);
        var signature = Sign($"qr_login:{login}:{fresh.GetProperty("challenge").GetString()}:{_id}:{ts}");
        var signed = new { deviceId = _id, timestampUtc = ts, signatureBase64 = signature };
        (await SendAsync(HttpMethod.Post, $"{path}/{login}/confirm", signed)).EnsureSuccessStatusCode();
        Assert.AreEqual(HttpStatusCode.Conflict, (await SendAsync(HttpMethod.Post, $"{path}/{login}/confirm", signed)).StatusCode);
        await SetLoginAsync(false);
        await SetLoginAsync(true);
        var result = await ReadAsync(await browser.GetAsync($"{path}/{login}/status"));
        Assert.AreEqual("expired", result.GetProperty("status").GetString());
        Assert.IsFalse(result.TryGetProperty("token", out _));
    }

    [TestMethod]
    public async Task AdminPolicyCanDisableQrAndControlEnrollment()
    {
        await SetLoginAsync(true);
        const string path = "/api/admin/mobile-policy";
        using var forwarded = new HttpRequestMessage(HttpMethod.Get, path);
        forwarded.Headers.Add("X-Forwarded-Host", "pudding.morenote.top");
        Assert.AreEqual(HttpStatusCode.Forbidden, (await _web.SendAsync(forwarded)).StatusCode);
        using var anonymous = Client();
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(path)).StatusCode);
        var issued = await ReadAsync(await anonymous.PostAsync("/api/auth/qr-login", null));
        var old = $"/api/auth/qr-login/{issued.GetProperty("loginId").GetString()}/status";
        (await _web.PutAsJsonAsync(path, new { qrLoginEnabled = false })).EnsureSuccessStatusCode();
        Assert.AreEqual(HttpStatusCode.Forbidden, (await anonymous.PostAsync("/api/auth/qr-login", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await anonymous.GetAsync(old)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await _web.PutAsJsonAsync($"/api/me/devices/{_id}/qr-login", new { enabled = true })).StatusCode);
        await SetLoginAsync(false);
        (await _web.PutAsJsonAsync(path, new { qrLoginEnabled = true })).EnsureSuccessStatusCode();
        await SetLoginAsync(true);
        Assert.AreEqual("expired", (await ReadAsync(await anonymous.GetAsync(old))).GetProperty("status").GetString());
        (await _web.PutAsJsonAsync(path, new { enabled = false })).EnsureSuccessStatusCode();
        Assert.AreEqual(HttpStatusCode.Forbidden, (await anonymous.PostAsync("/api/auth/qr-login", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await _web.PostAsync("/api/mobile/enrollments", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Get, "/api/me/devices")).StatusCode);
    }

    [TestMethod]
    public async Task AnonymousQrRequestsAreThrottledBeforeDeviceSignatureValidation()
    {
        using var client = Client();
        client.DefaultRequestHeaders.Add("X-Device-Id", "invalid");
        for (var i = 0; i < 12; i++)
        {
            using var response = await client.PostAsync("/api/auth/qr-login", null);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                Assert.IsNotNull(response.Headers.RetryAfter?.Delta);
                Assert.IsFalse(response.Headers.Contains("Set-Cookie"));
                return;
            }
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        }
        Assert.Fail("Expected the QR creation limit to run before device verification.");
    }

    [TestMethod]
    public async Task ExpiredLoginCannotBeConfirmedEvenWithFreshProof()
    {
        await SetLoginAsync(true);
        using var browser = Client();
        var qr = await ReadAsync(await browser.PostAsync("/api/auth/qr-login", null));
        var id = qr.GetProperty("loginId").GetString();
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        await db.Database.ExecuteSqlAsync($"UPDATE mobile_qr_logins SET expires_at_utc={DateTimeOffset.UtcNow.AddSeconds(-1)} WHERE login_id={id}");
        var ts = DateTime.UtcNow.ToString("O");
        var signature = Sign($"qr_login:{id}:{qr.GetProperty("challenge").GetString()}:{_id}:{ts}");
        var proof = new { deviceId = _id, timestampUtc = ts, signatureBase64 = signature };
        Assert.AreEqual(HttpStatusCode.Conflict, (await SendAsync(HttpMethod.Post, $"/api/auth/qr-login/{id}/confirm", proof)).StatusCode);
        var result = await ReadAsync(await browser.GetAsync($"/api/auth/qr-login/{id}/status"));
        Assert.AreEqual("expired", result.GetProperty("status").GetString());
        Assert.IsFalse(result.TryGetProperty("token", out _));
    }

    [TestMethod]
    public async Task QrOnlyOriginBrowserCanConsumeOnceAndRevocationBlocksRequests()
    {
        await SetLoginAsync(true);
        const string path = "/api/auth/qr-login";
        using var browser = Client();
        var qr = await ReadAsync(await browser.PostAsync(path, null));
        var login = qr.GetProperty("loginId").GetString();
        var challenge = qr.GetProperty("challenge").GetString();
        var ts = DateTime.UtcNow.ToString("O");
        var url = path + "/" + login;
        var proof = new { deviceId = _id, timestampUtc = ts, signatureBase64 = Sign($"qr_login:{login}:{challenge}:{_id}:{ts}") };
        (await _app.PostAsJsonAsync(url + "/confirm", proof)).EnsureSuccessStatusCode();
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _app.GetAsync(url + "/status")).StatusCode);
        var requests = await Task.WhenAll(browser.GetAsync(url + "/status"), browser.GetAsync(url + "/status"));
        var issuedTokens = 0;
        foreach (var response in requests)
        {
            if (response.StatusCode == HttpStatusCode.Conflict) continue;
            if ((await ReadAsync(response)).TryGetProperty("token", out _)) issuedTokens++;
        }
        Assert.AreEqual(1, issuedTokens);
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
        using var socket = Socket();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(24));
        var ct = timeout.Token;
        await socket.ConnectAsync(new UriBuilder(_web.BaseAddress!) { Scheme = "wss", Path = path }.Uri, ct);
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
        // Match Dart jsonEncode, including literal non-ASCII text and field order.
        const string body = """{"approvalId":"a","decision":"approve","reason":"同意","comment":"同意","suggestAutoRule":false,"idempotencyKey":"gesture","keyAlgorithm":"sm2"}""";
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Post, decide, JsonSerializer.Deserialize<JsonElement>(body))).StatusCode);
        var signed = body[..^1] + ",\"deviceSignature\":\"" + Sign(body, Sm2SignatureFormat.Raw) + "\"}";
        using var request = new HttpRequestMessage(HttpMethod.Post, decide) { Content = new StringContent(signed, Encoding.UTF8, "application/json") };
        foreach (var header in Headers("POST", decide)) request.Headers.Add(header.Key, header.Value);
        (await _app.SendAsync(request, ct)).EnsureSuccessStatusCode();
        await Receive("approval.resolved");
        await Receive("attention.resolved");
        var other = await _web.PostAsJsonAsync(decide, new { approvalId = "a", decision = "deny" }, ct);
        Assert.AreEqual(HttpStatusCode.Conflict, other.StatusCode);
        Assert.AreEqual("already_resolved", (await other.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("code").GetString());
    }

    [TestMethod]
    public async Task CrossEndContractsAlignWithFlutterF6AndWebAdminS2()
    {
        await SetLoginAsync(true);
        // 1. F6 QR login: bound mobile device inspects pending login metadata (never consumes/issues token), and can reject via VerifiedDevice header without body signature.
        using var browser = Client();
        var qr1 = await ReadAsync(await browser.PostAsync("/api/auth/qr-login", null));
        var login1 = qr1.GetProperty("loginId").GetString()!;
        var challenge1 = qr1.GetProperty("challenge").GetString()!;
        var inspect = await ReadAsync(await SendAsync(HttpMethod.Get, $"/api/auth/qr-login/{login1}/status"));
        Assert.AreEqual("pending", inspect.GetProperty("status").GetString());
        Assert.AreEqual(login1, inspect.GetProperty("loginId").GetString());
        Assert.AreEqual(challenge1, inspect.GetProperty("challenge").GetString());
        Assert.IsFalse(string.IsNullOrWhiteSpace(inspect.GetProperty("clientIp").GetString()));
        Assert.IsFalse(string.IsNullOrWhiteSpace(inspect.GetProperty("browserSummary").GetString()));
        Assert.IsFalse(inspect.TryGetProperty("token", out _));

        var rejectRes = await SendAsync(HttpMethod.Post, $"/api/auth/qr-login/{login1}/reject", new
        {
            deviceId = _id, keyAlgorithm = "sm2", timestampUtc = DateTime.UtcNow.ToString("O")
        });
        rejectRes.EnsureSuccessStatusCode();
        var browserAfterReject = await ReadAsync(await browser.GetAsync($"/api/auth/qr-login/{login1}/status"));
        Assert.AreEqual("rejected", browserAfterReject.GetProperty("status").GetString());

        // Confirming still returns deviceName to browser and still requires explicit SM2 body signature.
        var qr2 = await ReadAsync(await browser.PostAsync("/api/auth/qr-login", null));
        var login2 = qr2.GetProperty("loginId").GetString()!;
        var challenge2 = qr2.GetProperty("challenge").GetString()!;
        var confirmWithoutBodySig = await SendAsync(HttpMethod.Post, $"/api/auth/qr-login/{login2}/confirm", new
        {
            deviceId = _id, keyAlgorithm = "sm2", timestampUtc = DateTime.UtcNow.ToString("O")
        });
        Assert.AreEqual(HttpStatusCode.Unauthorized, confirmWithoutBodySig.StatusCode);
        var ts = DateTime.UtcNow.ToString("O");
        (await SendAsync(HttpMethod.Post, $"/api/auth/qr-login/{login2}/confirm", new
        {
            deviceId = _id, keyAlgorithm = "sm2", timestampUtc = ts,
            signatureBase64 = Sign($"qr_login:{login2}:{challenge2}:{_id}:{ts}")
        })).EnsureSuccessStatusCode();
        // Bound mobile inspecting confirmed login still must not get Web JWT token.
        var inspectConfirmed = await ReadAsync(await SendAsync(HttpMethod.Get, $"/api/auth/qr-login/{login2}/status"));
        Assert.IsFalse(inspectConfirmed.TryGetProperty("token", out _));
        var browserConfirmed = await ReadAsync(await browser.GetAsync($"/api/auth/qr-login/{login2}/status"));
        Assert.AreEqual("confirmed", browserConfirmed.GetProperty("status").GetString());
        Assert.AreEqual("test", browserConfirmed.GetProperty("deviceName").GetString());
        using var signedIn = Client();
        signedIn.DefaultRequestHeaders.Authorization = new("Bearer", browserConfirmed.GetProperty("token").GetString());
        var profile = await ReadAsync(await signedIn.GetAsync("/api/currentUser"));
        Assert.AreEqual("admin", profile.GetProperty("data").GetProperty("userid").GetString());
        (await signedIn.GetAsync("/api/admin/mobile-devices")).EnsureSuccessStatusCode();

        // 2. S2 Admin MobilePolicy aliases + Admin device list userName
        var updatedPolicy = await ReadAsync(await _web.PutAsJsonAsync("/api/admin/mobile-policy", new
        {
            enabled = true, qrLoginEnabled = true, defaultServerUrl = "https://pudding.morenote.top",
            allowLegacyEd25519 = false, accessTokenMinutes = 30, refreshTokenDays = 30,
            desktopEscalationDefaultSeconds = 90, appOfflineFeishuFallbackSeconds = 45
        }));
        Assert.AreEqual("https://pudding.morenote.top", updatedPolicy.GetProperty("defaultServerUrl").GetString());
        Assert.AreEqual(90, updatedPolicy.GetProperty("desktopEscalationDefaultSeconds").GetInt32());
        Assert.AreEqual(45, updatedPolicy.GetProperty("appOfflineFeishuFallbackSeconds").GetInt32());
        Assert.AreEqual(90, updatedPolicy.GetProperty("desktopEscalationSeconds").GetInt32());
        Assert.AreEqual(45, updatedPolicy.GetProperty("offlineFallbackSeconds").GetInt32());
        var adminDevices = await ReadAsync(await _web.GetAsync("/api/admin/mobile-devices"));
        Assert.IsTrue(adminDevices[0].TryGetProperty("userName", out _));

        // 3. S2 Web attention-preferences (object channels + soundVolume + mutedUntilUtc) & idle heartbeat
        var webPrefs = await ReadAsync(await _web.PutAsJsonAsync("/api/me/attention-preferences", new
        {
            level = "smart", soundVolume = 0.35, mutedUntilUtc = (string?)null,
            desktopEscalationSeconds = 90, quietHours = new { enabled = true, start = "22:00", end = "08:30" },
            lockScreenRedact = true, channels = new { web = true, mobileApp = true, feishu = true, sms = false }
        }));
        Assert.AreEqual("smart", webPrefs.GetProperty("level").GetString());
        Assert.AreEqual(JsonValueKind.Object, webPrefs.GetProperty("channels").ValueKind);
        Assert.AreEqual(0.35, webPrefs.GetProperty("soundVolume").GetDouble(), 0.001);
        var flutterPrefs = await ReadAsync(await SendAsync(HttpMethod.Put, "/api/me/attention-preferences", new
        {
            level = "attention_only", desktopEscalationSeconds = 60,
            quietHours = new { enabled = false, start = "22:30", end = "08:00" },
            lockScreenRedact = true, channels = new[] { "mobile_app" }
        }));
        Assert.AreEqual(JsonValueKind.Array, flutterPrefs.GetProperty("channels").ValueKind);
        (await _web.PostAsJsonAsync("/api/me/presence/heartbeat", new
        {
            deviceId = "web_tab_1", clientKind = "web", focusState = "idle", activeWorkspaceId = "default"
        })).EnsureSuccessStatusCode();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task MobileQuestionInboxWebsocketAndCrossClientAnswerFlow(bool fromMobile)
    {
        const string wsPath = "/ws/mobile/attention";
        using var socket = Socket();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(24));
        var ct = timeout.Token;
        await socket.ConnectAsync(new UriBuilder(_web.BaseAddress!) { Scheme = "wss", Path = wsPath }.Uri, ct);

        string mainSessionId;
        string questionId;
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var sp = scope.ServiceProvider;
            var paths = sp.GetRequiredService<PuddingDataPaths>();
            var sessions = sp.GetRequiredService<ISessionRepository>();
            var main = await sessions.EnsureMainAsync("default", "agent", "q-agent", "global:general-assistant", "admin", "q-agent");
            mainSessionId = main.SessionId;
            void WriteJson(string file, object value)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, JsonSerializer.Serialize(value, JsonSerializerOptions.Web));
            }
            WriteJson(paths.WorkspaceAgentRefFile("default", "q-agent"),
                new WorkspaceAgentRef { WorkspaceId = "default", AgentInstanceId = "q-agent" });
            WriteJson(Path.Combine(paths.AgentInstanceRoot("q-agent"), "manifest.json"), new AgentInstanceManifest
            {
                WorkspaceId = "default", AgentInstanceId = "q-agent", DisplayName = "联调助手",
                MainSessionId = mainSessionId, TemplateId = "global:general-assistant", Capabilities = new()
            });

            var tool = ActivatorUtilities.CreateInstance<AskUserQuestionTool>(sp);
            var form = new AskUserQuestionArgs
            {
                Title = "确认发布方案",
                Description = "请确认是否执行灰度发布",
                Images = [new("/api/files/preview-1", "灰度图")],
                Questions =
                [
                    new("q1", "single_select", "发布范围", true,
                        [new("canary", "灰度 10%", true), new("all", "全量")]),
                    new("q2", "free_text", "补充备注", false, Placeholder: "可选")
                ]
            };
            var response = await tool.ExecuteAsync(new()
            {
                ToolCallId = "question-call", ArgumentsJson = JsonSerializer.Serialize(form, JsonSerializerOptions.Web),
                Context = new()
                {
                    SessionId = mainSessionId, WorkspaceId = "default", AgentInstanceId = "q-agent",
                    ExecutionIdentity = new() { ConversationId = mainSessionId, RunId = "question-run", TraceId = null,
                        Kind = RuntimeExecutionKind.ConversationTurn, TaskBoardUserId = "admin" }
                }
            });
            Assert.IsTrue(response.Success, response.Error);
            questionId = JsonSerializer.Deserialize<QuestionDispatched>(response.Output, JsonSerializerOptions.Web)!.QuestionId;
        }

        async Task ReceiveAsync(string expectedType)
        {
            var bytes = new byte[8192];
            while (true)
            {
                var frame = await socket.ReceiveAsync(bytes.AsMemory(), ct);
                var json = JsonSerializer.Deserialize<JsonElement>(bytes.AsSpan(0, frame.Count));
                var eventType = json.GetProperty("eventType").GetString();
                if (eventType != expectedType) continue;
                Assert.AreEqual("default", json.GetProperty("workspaceId").GetString());
                Assert.AreEqual(questionId, json.GetProperty("payload").GetProperty("questionId").GetString());
                return;
            }
        }

        // 1. Mobile WS receives question.created from S3 AttentionWorker reading S1 IAgentUserQuestionStore.
        await ReceiveAsync("question.created");

        // 2. Mobile SM2-signed GET /api/me/attention-inbox and /api/me/questions both surface the full AgentQuestionDto.
        var inbox = await ReadAsync(await SendAsync(HttpMethod.Get, "/api/me/attention-inbox?workspaceId=default"));
        Assert.AreEqual(1, inbox.GetProperty("questions").GetArrayLength());
        var inboxQ = inbox.GetProperty("questions")[0];
        Assert.AreEqual(questionId, inboxQ.GetProperty("questionId").GetString());
        Assert.AreEqual("联调助手", inboxQ.GetProperty("agentName").GetString());
        Assert.AreEqual("api", inboxQ.GetProperty("agentSourceKind").GetString());
        Assert.IsTrue(inboxQ.GetProperty("questions")[0].GetProperty("allowOther").GetBoolean());
        Assert.IsTrue(DateTimeOffset.TryParse(inboxQ.GetProperty("createdAtUtc").GetString(), out _));

        var mobileList = await ReadAsync(await SendAsync(HttpMethod.Get, "/api/me/questions?workspaceId=default&status=pending"));
        Assert.AreEqual(1, mobileList.GetArrayLength());
        Assert.AreEqual(questionId, mobileList[0].GetProperty("questionId").GetString());
        var mobileSingle = await ReadAsync(await SendAsync(HttpMethod.Get, $"/api/me/questions/{questionId}"));
        Assert.AreEqual(mainSessionId, mobileSingle.GetProperty("sessionId").GetString());

        // Both clients may submit overrideFeedback alongside pre-selected recommended defaults.
        var answerPayload = new
        {
            idempotencyKey = "web-override-key-1",
            answers = new object[]
            {
                new { questionId = "q1", selectedOptionIds = new[] { "canary" } },
                new { questionId = "q2" }
            },
            overrideFeedback = "今晚先不发，明早 9 点灰度"
        };
        var route = $"/api/me/questions/{questionId}/answer";
        Task<HttpResponseMessage> Answer(object payload, bool mobile) => mobile
            ? SendAsync(HttpMethod.Post, route, payload) : _web.PostAsJsonAsync(route, payload, ct);
        var answered = await ReadAsync(await Answer(answerPayload, fromMobile));
        Assert.AreEqual("answered", answered.GetProperty("status").GetString());
        Assert.AreEqual("woken", answered.GetProperty("deliveryState").GetString());
        Assert.AreEqual(mainSessionId, answered.GetProperty("targetSessionId").GetString());
        var retry = await ReadAsync(await Answer(answerPayload, fromMobile));
        Assert.AreEqual(answered.GetProperty("deliveredMessageId").GetString(), retry.GetProperty("deliveredMessageId").GetString());

        // 4. Mobile WS receives question.answered and attention.resolved; another client with a new key gets 409 already_resolved.
        await ReceiveAsync("question.answered");
        await ReceiveAsync("attention.resolved");

        var late = await Answer(new
        {
            idempotencyKey = "mobile-late-key",
            answers = new[] { new { questionId = "q1", selectedOptionIds = new[] { "all" } } }
        }, !fromMobile);
        Assert.AreEqual(HttpStatusCode.Conflict, late.StatusCode);
        var conflictBody = await late.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.AreEqual("already_resolved", conflictBody.GetProperty("code").GetString());
        Assert.AreEqual("already_resolved", conflictBody.GetProperty("errorCode").GetString());
        Assert.AreEqual(fromMobile ? "mobile" : "web", conflictBody.GetProperty("resolvedByClient").GetString());

        // 5. Pending inbox is now clean.
        var afterInbox = await ReadAsync(await SendAsync(HttpMethod.Get, "/api/me/attention-inbox?workspaceId=default"));
        Assert.AreEqual(0, afterInbox.GetProperty("questions").GetArrayLength());
    }

    [TestMethod]
    public async Task RejectedCompressedKeyEnrollmentCannotBeRedeemed()
    {
        const string root = "/api/mobile/enrollments";
        var qr = await ReadAsync(await _web.PostAsJsonAsync(root, new { }));
        var id = qr.GetProperty("enrollmentId").GetString();
        var route = root + "/" + id;
        var full = Convert.FromHexString(_pair.PublicKeyHex);
        var compressed = full[..33];
        compressed[0] = (byte)(2 + (full[^1] & 1));
        var claim = await ReadAsync(await _app.PostAsJsonAsync(route + "/claim", new
        {
            platform = "android", deviceName = "test", appVersion = "1", keyAlgorithm = "sm2",
            devicePublicKeyBase64 = Convert.ToBase64String(compressed),
            signatureBase64 = Sign(id + ":" + qr.GetProperty("challenge").GetString(), Sm2SignatureFormat.Der)
        }));
        Assert.AreEqual(BitConverter.ToString(SmCryptoService.Sm3Hash(full), 0, 8).Replace('-', ':'),
            claim.GetProperty("keyFingerprint").GetString());
        (await _web.PostAsJsonAsync(route + "/reject", new { })).EnsureSuccessStatusCode();
        var status = await ReadAsync(await _app.GetAsync(route + "/status?pollToken=" + claim.GetProperty("pollToken").GetString()));
        Assert.AreEqual("rejected", status.GetProperty("status").GetString());
        Assert.IsFalse(status.TryGetProperty("accessToken", out _));
        Assert.AreEqual(HttpStatusCode.Conflict, (await _web.PostAsync(route + "/approve", null)).StatusCode);
        (await _web.DeleteAsync("/api/admin/mobile-devices/" + _id)).EnsureSuccessStatusCode();
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await RefreshAsync(_refresh)).StatusCode);
    }

    [TestMethod]
    public async Task QrOriginsAndDeviceAlgorithmFollowTheMobileProfile()
    {
        await SetLoginAsync(true);
        const string policy = "/api/admin/mobile-policy";
        foreach (var invalid in new[] { "http://localhost:8080", "https://example.test/admin", "https://example.test?x", "https://example.test/#fragment", "https://name@example.test" })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await _web.PutAsJsonAsync(policy, new { defaultServerUrl = invalid })).StatusCode);

        const string external = "https://mobile.example.test:8443";
        var saved = await ReadAsync(await _web.PutAsJsonAsync(policy, new { defaultServerUrl = external + "/" }));
        Assert.AreEqual(external, saved.GetProperty("defaultServerUrl").GetString());
        foreach (var route in new[] { "/api/mobile/enrollments", "/api/auth/qr-login" })
        {
            var qr = await ReadAsync(await _web.PostAsJsonAsync(route, new { }));
            Assert.AreEqual(external, qr.GetProperty("server").GetString());
            Assert.AreEqual("sm2", qr.GetProperty("keyAlgorithm").GetString());
        }
        const string path = "/api/me/devices";
        using var req = new HttpRequestMessage(HttpMethod.Get, path);
        foreach (var field in Headers("GET", path))
            req.Headers.Add(field.Key, field.Key == "X-Device-Key-Algorithm" ? "other" : field.Value);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _app.SendAsync(req)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Get, path, offset: 6)).StatusCode);
    }

    private static async Task<JsonElement> ReceiveAsync(ClientWebSocket socket, string type, CancellationToken ct)
    {
        var bytes = new byte[8192];
        var frame = await socket.ReceiveAsync(bytes.AsMemory(), ct);
        Assert.IsTrue(frame.EndOfMessage);
        Assert.AreEqual(WebSocketMessageType.Text, frame.MessageType);
        var json = JsonSerializer.Deserialize<JsonElement>(bytes.AsSpan(0, frame.Count));
        Assert.AreEqual(type, json.GetProperty("eventType").GetString());
        Assert.AreEqual("default", json.GetProperty("workspaceId").GetString());
        Assert.IsTrue(json.GetProperty("occurredAtUtc").TryGetDateTimeOffset(out _));
        Assert.IsTrue(Guid.TryParse(json.GetProperty("eventId").GetString(), out _));
        return json.GetProperty("payload");
    }

    [TestMethod]
    public async Task RotatedDeviceGrantsLeaseRevokesAndPromotesOnLiveCliGate()
    {
        var rotated = await ReadAsync(await RefreshAsync(_refresh));
        _access = rotated.GetProperty("accessToken").GetString()!;
        using var socket = Socket();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(32));
        var ct = timeout.Token;
        await socket.ConnectAsync(new UriBuilder(_origin) { Scheme = "wss", Path = "/ws/mobile/attention" }.Uri, ct);
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        var session = new BridgeSession("default", "cli-agent", "admin", "session:cli", "cli:antigravity", "rev");
        var turn = new BridgeTurn(session, "turn", "op", "attempt", new BridgeOrigin.UserChat());
        var expires = DateTimeOffset.UtcNow.AddMinutes(1);
        var run = new ExecutionRunEntity
        {
            RunId = "run", CommandId = "cmd", ConversationId = session.SessionId, TurnId = turn.TurnId,
            WorkerId = "worker", Status = "running", Attempt = 1, LeaseUntil = expires.ToUnixTimeMilliseconds()
        };
        db.ExecutionRuns.Add(run);
        await db.SaveChangesAsync(ct);
        var lease = new ExecutionLease(run.CommandId, run.WorkerId, session.WorkspaceId, session.SessionId,
            turn.TurnId, run.RunId, run.FencingToken, expires) { TraceId = null };
        var gate = new StudioCliApprovals(lease, _factory.Services.GetRequiredService<IServiceScopeFactory>(), null);
        Task<string> Ask(string id) => gate.RequestAsync(new(new(turn, id, "call-" + id), "studio_turn_context", null, expires), ct);

        var first = Ask("initial");
        var pending = await ReceiveAsync(socket, "approval.requested", ct);
        Assert.AreEqual("initial", pending.GetProperty("approvalId").GetString());
        const string decide = "/api/sessions/session%3Acli/decide";
        var answer = await ReadAsync(await SendAsync(HttpMethod.Post, decide, new
        {
            approvalId = "initial", decision = "approve_lease", leaseScope = "agent_workspace_tool",
            leaseMinutes = 15, suggestAutoRule = true, idempotencyKey = "first", comment = "已核对"
        }));
        Assert.AreEqual("approved", answer.GetProperty("status").GetString());
        Assert.AreEqual("allow_once", await first);
        await ReceiveAsync(socket, "approval.resolved", ct);
        var muted = await ReceiveAsync(socket, "attention.resolved", ct);
        Assert.AreEqual("initial", muted.GetProperty("attentionId").GetString());
        var detected = await ReceiveAsync(socket, "approval.hotspot_detected", ct);
        Assert.AreEqual("allow_once", await Ask("leased").WaitAsync(TimeSpan.FromSeconds(4), ct));
        var active = await ReadAsync(await _web.GetAsync("/api/tool-approval/leases", ct));
        var grantId = active[0].GetProperty("leaseId").GetString();
        (await _web.DeleteAsync("/api/tool-approval/leases/" + grantId, ct)).EnsureSuccessStatusCode();
        var again = Ask("revoked");
        await ReceiveAsync(socket, "approval.requested", ct);
        var rejected = await ReadAsync(await SendAsync(HttpMethod.Post, decide, new { approvalId = "revoked", decision = "reject" }));
        Assert.AreEqual("denied", rejected.GetProperty("status").GetString());
        Assert.AreEqual("deny", await again);
        await ReceiveAsync(socket, "approval.resolved", ct);
        await ReceiveAsync(socket, "attention.resolved", ct);
        var hotspots = await ReadAsync(await SendAsync(HttpMethod.Get, "/api/me/approval-hotspots"));
        var hotspotId = hotspots[0].GetProperty("hotspotId").GetString();
        Assert.AreEqual(hotspotId, detected.GetProperty("hotspotId").GetString());
        var rule = await ReadAsync(await SendAsync(HttpMethod.Post, "/api/approval-rules/promote",
            new { hotspotId, scope = hotspots[0].GetProperty("scope").GetString() }));
        Assert.AreEqual("promoted", rule.GetProperty("status").GetString());
        var list = await ReadAsync(await _web.GetAsync("/api/tool-approval/allowlist", ct));
        Assert.IsTrue(list.GetProperty("items").EnumerateArray().Any(item =>
            item.GetProperty("ruleId").GetString() == rule.GetProperty("ruleId").GetString()));
        var stats = await ReadAsync(await _web.GetAsync("/api/tool-approval/stats", ct));
        Assert.IsTrue(stats.GetProperty("enabledAllowlistRuleCount").GetInt64() > 0);
        Assert.AreEqual("allow_once", await Ask("promoted").WaitAsync(TimeSpan.FromSeconds(4), ct));
        var audit = await db.ConversationEvents.Where(e => e.Type == "cli.tool.decision").OrderBy(e => e.Id)
            .Select(e => e.Payload).ToListAsync(ct);
        Assert.AreEqual(grantId, JsonSerializer.Deserialize<JsonElement>(audit[1]).GetProperty("grantId").GetString());
        Assert.AreEqual(rule.GetProperty("ruleId").GetString(), JsonSerializer.Deserialize<JsonElement>(audit[3]).GetProperty("grantId").GetString());
        Assert.AreEqual(2, await db.ConversationEvents.CountAsync(e => e.Type == "approval.requested", ct));
    }

    [TestMethod]
    public async Task FirstTurnAndTaskConfirmationUseLiveWireIds()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        var store = scope.ServiceProvider.GetRequiredService<IConversationEventStore>();
        db.ChatExecutionCommands.Add(new ChatExecutionCommandEntity
        {
            CommandId = "chat", SessionId = "chat-session", AgentInstanceId = "agent", TurnId = "turn",
            MessageId = "message", UserId = "admin", WorkspaceId = "default", Status = "running"
        });
        await db.SaveChangesAsync();
        using var socket = Socket();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(36));
        var ct = timeout.Token;
        await socket.ConnectAsync(new UriBuilder(_origin) { Scheme = "wss", Path = "/ws/mobile/attention" }.Uri, ct);
        NewConversationEvent Chat(string type, object payload) => new(Guid.NewGuid().ToString("N"), type, 1,
            "default", "turn", "chat", "run", "message", null, null, null,
            JsonSerializer.SerializeToElement(payload), AgentId: "agent");
        await store.AppendAsync("chat-session", -1,
            [Chat(ConversationEventTypes.MessageContentAppended, new { delta = "首条" }),
             Chat(ConversationEventTypes.TurnCompleted, new { status = "completed" })],
            EventWriteCondition.ForRun("run", 0), ct);
        var delta = await ReceiveAsync(socket, "chat.turn_delta", ct);
        Assert.AreEqual("首条", delta.GetProperty("delta").GetString());
        var completed = await ReceiveAsync(socket, "chat.turn_completed", ct);
        Assert.AreEqual("chat-session", completed.GetProperty("sessionId").GetString());
        Assert.AreEqual("agent", completed.GetProperty("agentId").GetString());

        const string path = "/api/workspaces/default/tasks";
        var created = await ReadAsync(await SendAsync(HttpMethod.Post, path, new { title = "确认单" }));
        var id = created.GetProperty("taskId").GetString();
        var batch = await ReadAsync(await SendAsync(HttpMethod.Post, path + "/batch",
            new { taskIds = new[] { id }, status = "Ready" }));
        Assert.AreEqual(1, batch.GetProperty("succeededCount").GetInt32());
        Assert.AreEqual(id, (await ReceiveAsync(socket, "task.updated", ct)).GetProperty("taskId").GetString());
        // Simulate the workflow reaching its human checkpoint. The HTTP inbox and WSS
        // must agree on the request id even though the task id stays unchanged.
        var task = await db.WorkspaceTasks.SingleAsync(t => t.TaskId == id, ct);
        task.Status = WorkspaceTaskStatus.Blocked;
        task.BlockerKind = "approval_required";
        await db.SaveChangesAsync(ct);
        var snapshot = await ReadAsync(await SendAsync(HttpMethod.Get, "/api/me/attention-inbox?workspaceId=default"));
        var confirmationId = snapshot.GetProperty("taskConfirmations")[0].GetProperty("confirmationId").GetString();
        var pending = await ReceiveAsync(socket, "task.confirmation_requested", ct);
        Assert.AreEqual(id, pending.GetProperty("taskId").GetString());
        Assert.AreEqual(confirmationId, pending.GetProperty("confirmationId").GetString());
        task.Status = WorkspaceTaskStatus.Ready;
        task.BlockerKind = null;
        await db.SaveChangesAsync(ct);
        var resolved = await ReceiveAsync(socket, "attention.resolved", ct);
        Assert.AreEqual(confirmationId, resolved.GetProperty("attentionId").GetString());
        Assert.AreEqual(confirmationId, resolved.GetProperty("confirmationId").GetString());
    }
}
