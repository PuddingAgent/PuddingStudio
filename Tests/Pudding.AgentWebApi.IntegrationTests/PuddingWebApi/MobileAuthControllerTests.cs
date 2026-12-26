using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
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
        var signingPath = path.Split('?', 2)[0];
        foreach (var field in Headers(method.Method, signingPath, offset)) req.Headers.Add(field.Key, field.Value);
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

    [TestMethod]
    public async Task CrossEndContractsAlignWithFlutterF6AndWebAdminS2()
    {
        // 1. F6 QR login: bound mobile device inspects pending login metadata (never consumes/issues token), and can reject via VerifiedDevice header without body signature.
        using var browser = _factory.CreateClient();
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
        Assert.IsTrue(browserConfirmed.TryGetProperty("token", out _));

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
    public async Task MobileQuestionInboxWebsocketAndCrossClientAnswerFlow()
    {
        const string wsPath = "/ws/mobile/attention";
        using var socket = new ClientWebSocket();
        foreach (var pair in Headers("GET", wsPath)) socket.Options.SetRequestHeader(pair.Key, pair.Value);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(24));
        var ct = timeout.Token;
        await socket.ConnectAsync(new UriBuilder(_web.BaseAddress!) { Scheme = "ws", Path = wsPath }.Uri, ct);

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

            var dispatcher = sp.GetRequiredService<IAgentUserQuestionDispatcher>();
            var dispatched = await dispatcher.AskAsync(
                new QuestionOrigin("default", "q-agent", mainSessionId, "admin", "api", null),
                new AskUserQuestionArgs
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
                }, ct);
            questionId = dispatched.QuestionId;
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

        // 3. Web S2 AskUserQuestionCard submits overrideFeedback alongside pre-selected recommended defaults -> 200 OK.
        var webPayload = new
        {
            idempotencyKey = "web-override-key-1",
            answers = new object[]
            {
                new { questionId = "q1", selectedOptionIds = new[] { "canary" } },
                new { questionId = "q2" }
            },
            overrideFeedback = "今晚先不发，明早 9 点灰度"
        };
        var answered = await ReadAsync(await _web.PostAsJsonAsync($"/api/me/questions/{questionId}/answer", webPayload, ct));
        Assert.AreEqual("answered", answered.GetProperty("status").GetString());
        Assert.AreEqual("woken", answered.GetProperty("deliveryState").GetString());
        Assert.AreEqual(mainSessionId, answered.GetProperty("targetSessionId").GetString());
        var retry = await ReadAsync(await _web.PostAsJsonAsync($"/api/me/questions/{questionId}/answer", webPayload, ct));
        Assert.AreEqual(answered.GetProperty("deliveredMessageId").GetString(), retry.GetProperty("deliveredMessageId").GetString());

        // 4. Mobile WS receives question.answered and attention.resolved; mobile retry with new key gets 409 already_resolved.
        await ReceiveAsync("question.answered");
        await ReceiveAsync("attention.resolved");

        var mobileConflict = await SendAsync(HttpMethod.Post, $"/api/me/questions/{questionId}/answer", new
        {
            idempotencyKey = "mobile-late-key",
            answers = new[] { new { questionId = "q1", selectedOptionIds = new[] { "all" } } }
        });
        Assert.AreEqual(HttpStatusCode.Conflict, mobileConflict.StatusCode);
        var conflictBody = await mobileConflict.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.AreEqual("already_resolved", conflictBody.GetProperty("code").GetString());
        Assert.AreEqual("already_resolved", conflictBody.GetProperty("errorCode").GetString());
        Assert.AreEqual("web", conflictBody.GetProperty("resolvedByClient").GetString());

        // 5. Pending inbox is now clean.
        var afterInbox = await ReadAsync(await SendAsync(HttpMethod.Get, "/api/me/attention-inbox?workspaceId=default"));
        Assert.AreEqual(0, afterInbox.GetProperty("questions").GetArrayLength());
    }
}
