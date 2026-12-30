using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingCode.Abstractions;
using PuddingCode.Models;
using PuddingCode.Platform;
using PuddingCode.Tools;
using PuddingCode.Tasks;
using PuddingCrypto;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Mobile;
using PuddingPlatform.Services.Tasks;
using PuddingRuntime.Services.Tools;

namespace PuddingPlatformTests.Controllers;

[TestClass]
public sealed class MobileApprovalControllerTests
{
    private readonly SqliteConnection _keeper = new($"Data Source=file:mobile-{Guid.NewGuid():N}?mode=memory&cache=shared");
    private ServiceProvider _services = null!;
    private PlatformDbContext _db = null!;
    private ConversationEventStore _store = null!;
    private ApprovalController _api = null!;
    private ApprovalGrants _grants = null!;
    private readonly FakeAttentionDelivery _fallback = new();

    public class ApprovalSessionStub : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args) => Task.FromResult(default(SessionState));
    }

    private sealed class FakeAttentionDelivery : IFeishuRecipientDirectory, IMessageSystem
    {
        public List<MessageEnvelope> Sent { get; } = [];
        public Task<IReadOnlyList<FeishuRecipient>> ListAsync(string ws, string agent, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<FeishuRecipient>>([new("test", "test", "fake")]);

        public Task<MessageSendResult> SendAsync(MessageEnvelope envelope, CancellationToken ct)
        {
            Sent.Add(envelope);
            return Task.FromResult(new MessageSendResult { MessageId = envelope.MessageId, RoomId = envelope.RoomId, DeliveryIds = ["test"] });
        }
    }

    [TestInitialize]
    public async Task Init()
    {
        await _keeper.OpenAsync();
        var services = new ServiceCollection();
        services.AddDbContextFactory<PlatformDbContext>(o => o.UseSqlite(_keeper.ConnectionString));
        services.AddLogging();
        services.AddOptions();
        services.AddSingleton<ICommittedEventSignal, CommittedEventSignal>();
        services.AddSingleton<ApprovalDecisionProjection>(PuddingPlatform.Services.Mobile.ApprovalGrants.ProjectAsync);
        services.AddSingleton<ConversationEventStore>();
        services.AddSingleton<IToolApprovalAllowlistStore, InMemoryToolApprovalAllowlistStore>();
        services.AddSingleton<IToolApprovalAuditStore, InMemoryToolApprovalAuditStore>();
        services.AddSingleton<IFeishuRecipientDirectory>(_fallback);
        services.AddSingleton<IMessageSystem>(_fallback);
        services.AddScoped<ApprovalGrants>();
        services.AddScoped<AttentionInbox>();
        _services = services.BuildServiceProvider();
        _db = _services.GetRequiredService<PlatformDbContext>();
        await _db.Database.EnsureCreatedAsync();
        await MobileSchema.EnsureAsync(_db);
        await MobileSchema.EnsureAsync(_db);
        await WorkspaceTaskSchemaBootstrapper.EnsureCreatedAsync(_db);
        _db.AppUsers.Add(new AppUserEntity { UserId = "alice", Username = "Alice", UserType = UserType.Admin });
        await _db.SaveChangesAsync();
        _store = _services.GetRequiredService<ConversationEventStore>();
        _grants = _services.GetRequiredService<ApprovalGrants>();
        var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "alice")], "test")) };
        _api = new(_store, DispatchProxy.Create<ISessionStateManager, ApprovalSessionStub>(), NullLogger<ApprovalController>.Instance)
            { ControllerContext = new() { HttpContext = http } };
    }

    [TestCleanup]
    public async Task Close()
    {
        await _services.DisposeAsync();
        await _keeper.DisposeAsync();
    }

    private Task RequestAsync(string id, string risk = "normal", string? taskId = null) =>
        _store.AppendAsync("session", -1, [new NewConversationEvent("request-" + id, "approval.requested", 1,
            "default", "t", "c", "r", null, id, null, null, JsonSerializer.SerializeToElement(new
            {
                approvalId = id, taskId, actorId = "alice", toolName = "studio_turn_context", scope = "context", riskLevel = risk
            }), AgentId: "agent")], EventWriteCondition.ForRun("r", 0), default);

    [TestMethod]
    public void DeviceSignaturesUseBothEncodingsAndOneCanonicalFingerprint()
    {
        var pair = SmCryptoService.GenerateSm2KeyPair(false);
        var full = Convert.FromHexString(pair.PublicKeyHex);
        var compressed = full[..33];
        compressed[0] = (byte)(2 + (full[^1] & 1));
        var expected = BitConverter.ToString(SmCryptoService.Sm3Hash(full), 0, 8).Replace('-', ':');
        const string message = "enrollment:challenge";
        foreach (var format in new[] { Sm2SignatureFormat.Der, Sm2SignatureFormat.Raw })
        {
            var proof = Convert.ToBase64String(SmCryptoService.Sm2Sign(Encoding.UTF8.GetBytes(message), pair.PrivateKeyHex, format: format));
            foreach (var key in new[] { full, compressed })
            {
                Assert.AreEqual(expected, DeviceProof.Verify(Convert.ToBase64String(key), message, proof));
                Assert.IsNull(DeviceProof.Verify(Convert.ToBase64String(key), "other", proof));
            }
        }
        Assert.IsTrue(DeviceProof.Fresh(DateTime.UtcNow.ToString("O")));
        Assert.IsFalse(DeviceProof.Fresh(DateTime.UtcNow.AddMinutes(-6).ToString("O")));
    }

    [TestMethod]
    public async Task OldAndNewValuesDeduplicateAndResolveConflict()
    {
        foreach (var decision in new[] { "allow_once", "always_allow", "deny", "approve", "reject" })
        {
            await RequestAsync(decision);
            var request = new DecideApprovalRequest(decision, decision, Comment: "确认", IdempotencyKey: "once-" + decision);
            Assert.IsInstanceOfType<OkObjectResult>(await _api.Decide("session", request, default));
            Assert.IsInstanceOfType<OkObjectResult>(await _api.Decide("session", request, default));
            var conflict = Assert.IsInstanceOfType<ConflictObjectResult>(await _api.Decide("session",
                request with { IdempotencyKey = "different" }, default));
            var json = JsonSerializer.SerializeToElement(conflict.Value);
            Assert.AreEqual(409, conflict.StatusCode);
            Assert.AreEqual("already_resolved", json.GetProperty("code").GetString());
            Assert.AreEqual("already_resolved", json.GetProperty("errorCode").GetString());
        }
        var hotspot = (await _grants.HotspotsAsync("alice", default)).Single();
        Assert.AreEqual(3, hotspot.Count);
        Assert.AreEqual("active", hotspot.Status);
        var ruleId = await _grants.PromoteAsync("alice", hotspot, default);
        Assert.IsNotNull(ruleId);
        Assert.AreEqual(ruleId, await MatchAsync("agent"));
        Assert.IsEmpty(await _grants.HotspotsAsync("alice", default));
    }

    private Task<string?> MatchAsync(string agent) =>
        _grants.MatchAsync("alice", "default", agent, null, "studio_turn_context", "context", default);

    [TestMethod]
    public async Task LeaseAndSuggestionAreBoundToTheReviewedOperation()
    {
        await RequestAsync("lease");
        var request = new DecideApprovalRequest("lease", "approve_lease", LeaseScope: "agent_workspace_tool",
            LeaseMinutes: 15, SuggestAutoRule: true);
        Assert.IsInstanceOfType<BadRequestObjectResult>(await _api.Decide("session", request with { LeaseMinutes = 90 }, default));
        Assert.IsInstanceOfType<OkObjectResult>(await _api.Decide("session", request, default));
        var active = (await _grants.LeasesAsync("alice", default)).Single();
        Assert.AreEqual(active.LeaseId, await MatchAsync("agent"));
        Assert.IsNull(await MatchAsync("other"));
        Assert.HasCount(1, await _grants.HotspotsAsync("alice", default));
        await _db.Database.ExecuteSqlAsync($"UPDATE tool_approval_leases SET revoked_at_utc={DateTimeOffset.UtcNow}");
        Assert.IsNull(await MatchAsync("agent"));
    }

    [TestMethod]
    public async Task TaskLeaseIsNotInheritedByAnotherTaskOrByReopening()
    {
        var task = new WorkspaceTaskEntity { TaskId = "card", WorkspaceId = "default", Title = "review",
            Status = WorkspaceTaskStatus.InProgress, CreatedAtUtc = DateTimeOffset.UtcNow, UpdatedAtUtc = DateTimeOffset.UtcNow };
        _db.WorkspaceTasks.Add(task);
        await _db.SaveChangesAsync();
        await RequestAsync("scoped", taskId: task.TaskId);
        Assert.IsInstanceOfType<OkObjectResult>(await _api.Decide("session",
            new("scoped", "approve_lease", LeaseScope: "current_task"), default));
        Task<string?> Match(string current) =>
            _grants.MatchAsync("alice", "default", "agent", current, "studio_turn_context", "context", default);
        Assert.IsNotNull(await Match(task.TaskId));
        Assert.IsNull(await Match("elsewhere"));
        task.Status = WorkspaceTaskStatus.Cancelled;
        _db.TaskEvents.Add(new TaskEventEntity { EventId = "closed", TaskId = task.TaskId, WorkspaceId = "default",
            EventType = TaskEventType.TaskCancelled, Sequence = 1, CreatedAtUtc = DateTimeOffset.UtcNow });
        await _db.SaveChangesAsync();
        Assert.IsNull(await Match(task.TaskId));
        task.Status = WorkspaceTaskStatus.Ready;
        await _db.SaveChangesAsync();
        Assert.IsNull(await Match(task.TaskId));
    }

    [TestMethod]
    public async Task HighRiskChecksOriginalUtf8BeforeResolution()
    {
        await RequestAsync("risk", "high");
        var pair = SmCryptoService.GenerateSm2KeyPair(false);
        _api.HttpContext.Items[typeof(VerifiedDevice)] = new VerifiedDevice("d",
            Convert.ToBase64String(Convert.FromHexString(pair.PublicKeyHex)), "alice");
        const string raw = """{"approvalId":"risk","decision":"approve","comment":"同意"}""";
        var proof = Convert.ToBase64String(SmCryptoService.Sm2Sign(Encoding.UTF8.GetBytes(raw), pair.PrivateKeyHex));
        var request = new DecideApprovalRequest("risk", "approve", Comment: "同意", DeviceSignature: proof);
        var signed = raw[..^1] + ",\"deviceSignature\":\"" + proof + "\"}";
        _api.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(signed.Replace("同意", "不同意")));
        Assert.IsInstanceOfType<UnauthorizedResult>(await _api.Decide("session", request, default));
        _api.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(signed));
        Assert.IsInstanceOfType<OkObjectResult>(await _api.Decide("session", request, default));
    }

    [TestMethod]
    public async Task InboxIsPersonalAndOfflineEscalationIsOnceOnly()
    {
        await RequestAsync("offline");
        var inbox = _services.GetRequiredService<AttentionInbox>();
        Assert.IsEmpty((await inbox.ReadAsync("other", null, false, default)).Approvals);
        Assert.HasCount(1, (await inbox.ReadAsync("alice", null, false, default)).Approvals);
        var now = DateTimeOffset.UtcNow;
        await _db.Database.ExecuteSqlAsync($"""
            INSERT INTO mobile_devices(device_id,user_id,device_name,platform,key_algorithm,device_public_key_b64,key_fingerprint,status,created_at_utc)
            VALUES('d','alice','test','ios','sm2','fake','fake','active',{now})
            """);
        var presence = new UserPresenceTracker();
        presence.Beat("alice", new("d", "mobile_app", "focused", "default", null, null), now.AddSeconds(10));
        var worker = new AttentionWorker(_services.GetRequiredService<IServiceScopeFactory>(), new(), presence,
            NullLogger<AttentionWorker>.Instance);
        await worker.ReconcileAsync(now, default);
        await worker.ReconcileAsync(now.AddSeconds(39), default);
        Assert.IsEmpty(_fallback.Sent);
        await worker.ReconcileAsync(now.AddSeconds(41), default);
        await worker.ReconcileAsync(now.AddSeconds(43), default);
        Assert.HasCount(1, _fallback.Sent);
        Assert.AreEqual("feishu:test", _fallback.Sent.Single().To.Single().Id);
    }
}
