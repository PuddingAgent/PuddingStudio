using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using PuddingAgentHub.Contracts;
using PuddingCode.Platform;
using PuddingCode.Tasks;
using PuddingHost.Services;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Tasks;

namespace PuddingWebApiTests;

[TestClass, TestCategory("Component.PuddingWebApi")]
public sealed class TaskAssignmentDiagnosticsTests
{
    private readonly SqliteConnection connection = new("Data Source=:memory:");
    private readonly DateTimeOffset now = DateTimeOffset.UtcNow;
    private PlatformDbContext db = null!;
    private TaskAgentCommandService tasks = null!;
    private ExecutionLease lease = null!;
    private HubScope scope = null!;

    [TestInitialize]
    public async Task Initialize()
    {
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<PlatformDbContext>().UseSqlite(connection).Options;
        db = new(options);
        await db.Database.EnsureCreatedAsync();
        tasks = new(new PooledDbContextFactory<PlatformDbContext>(options), new ManualAlwaysAllowFence());
        var deadline = now.AddMinutes(5);
        scope = new(new("ws", "alice", "agent"), "session", "turn", 1, HubMode.Standalone, "Service", "repo",
            HubPermissions.AssignedTasks, [], deadline, 0, 0, "task");
        lease = new("cmd", "worker", "ws", "session", "turn", "run", 1, deadline) { TraceId = null };
        db.ExecutionRuns.Add(new()
        {
            FencingToken = 1, RunId = "run", CommandId = "cmd", WorkerId = "worker", ConversationId = "session",
            TurnId = "turn", Status = "running", LeaseUntil = deadline.ToUnixTimeMilliseconds()
        });
        db.WorkspaceTasks.Add(new()
        {
            TaskId = "task", WorkspaceId = "ws", ActiveAssignmentId = "grant", Status = WorkspaceTaskStatus.InProgress
        });
        db.TaskAssignmentAttempts.Add(new()
        {
            AttemptId = "grant", AgentId = "agent", TaskId = "task", WorkspaceId = "ws",
            Status = AssignmentAttemptStatus.InProgress
        });
        db.TaskExecutionBindings.Add(new()
        {
            AssignmentId = "grant", TaskId = "task", SessionId = "session", ExecutionId = "run", DeliveryId = "delivery"
        });
        await db.SaveChangesAsync();
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        await db.DisposeAsync();
        await connection.DisposeAsync();
    }

    private RuntimeActivityEntity Add(string trace = "probe")
    {
        var activity = new RuntimeActivityEntity
        {
            ActivityId = Guid.NewGuid().ToString("N"), WorkspaceId = "ws", SessionId = "session", UserId = "alice",
            StartedAtUtc = now.AddMinutes(-1).ToString("O"), Component = "llm_gateway", Status = "failed",
            ErrorCode = "transport.connect_failed", TraceId = trace
        };
        db.RuntimeActivities.Add(activity);
        return activity;
    }

    private Task<JsonElement> Read(object request, string assignment = "grant") =>
        TaskAssignmentDiagnostics.ReadAsync(db, tasks, scope, lease, assignment,
            JsonSerializer.SerializeToElement(request, HubWire.Json), default);

    [TestMethod]
    public async Task FiltersBeforeLimitAndExcludesOtherWorkspacesSessionsAndUsers()
    {
        Add().DurationMs = 17;
        Add().WorkspaceId = "other";
        Add().WorkspaceId = null;
        Add().SessionId = "other-session";
        Add().UserId = "bob";
        Add().Component = "connector";
        Add().ErrorCode = "transport.dns_failed";
        Add("different-trace");
        Add().StartedAtUtc = now.ToString("O");
        Add().StartedAtUtc = now.AddMinutes(-2).ToString("O");
        await db.SaveChangesAsync();

        await db.Database.ExecuteSqlRawAsync("PRAGMA query_only = ON");
        var page = await Read(new
        {
            fromUtc = now.AddMinutes(-1).ToOffset(TimeSpan.FromHours(8)), toUtc = now,
            component = "llm_gateway", errorCode = "transport.connect_failed", traceId = "probe", limit = 1
        });
        Assert.IsFalse(page.GetProperty("truncated").GetBoolean(), "Only the current workspace row may match");
        var entry = page.GetProperty("entries").EnumerateArray().Single();
        Assert.AreEqual(17L, entry.GetProperty("durationMs").GetInt64());
        Assert.AreEqual("无法连接到模型服务端点。", entry.GetProperty("text").GetString());
    }

    [TestMethod]
    public async Task RejectsScopeOverridesAndStaleOrMissingAssignments()
    {
        async Task Forbidden(object request, string assignment = "grant")
        {
            var error = await Assert.ThrowsExactlyAsync<HubException>(() => Read(request, assignment));
            Assert.AreEqual(HubError.Forbidden, error.Code);
        }

        await Forbidden(new { workspaceId = "other" });
        await Forbidden(new { workspace_id = "other" });
        await Forbidden(new { }, "");
        await Forbidden(new { }, "old-grant");
        var original = lease;
        lease = original with { WorkspaceId = "other" };
        await Forbidden(new { });
        lease = original with { FencingToken = 2 };
        await Forbidden(new { });
        lease = original;
        await db.ExecutionRuns.ExecuteUpdateAsync(s => s.SetProperty(r => r.LeaseUntil, now.AddMinutes(-1).ToUnixTimeMilliseconds()));
        await Forbidden(new { });
        await db.ExecutionRuns.ExecuteUpdateAsync(s => s.SetProperty(r => r.LeaseUntil, scope.ExpiresAt.ToUnixTimeMilliseconds()));
        await db.TaskExecutionBindings.ExecuteUpdateAsync(s => s.SetProperty(b => b.ExecutionId, "other-run"));
        await Forbidden(new { });
        await db.TaskExecutionBindings.ExecuteUpdateAsync(s => s.SetProperty(b => b.ExecutionId, "run"));
        await db.TaskAssignmentAttempts.ExecuteUpdateAsync(s => s.SetProperty(a => a.ReleasedAtUtc, now));
        await Forbidden(new { });
    }

    [TestMethod]
    public async Task SanitizesIdentifiersAndNeverReturnsRawText()
    {
        var row = Add("sk-0123456789abcdef");
        row.Component = @"C:\Users\sample\.ssh\id_rsa";
        row.ErrorCode = "Bearer abcdef0123456789";
        row.Summary = "private conversation";
        row.ErrorMessage = "API Key: hidden-example";
        row.MetadataJson = """{"credential":"/home/alice/.config/private.json"}""";
        await db.SaveChangesAsync();

        var page = await Read(new { });
        var entry = page.GetProperty("entries").EnumerateArray().Single();
        foreach (var name in new[] { "traceId", "component", "errorCode" })
            Assert.AreEqual("***REDACTED***", entry.GetProperty(name).GetString(), name);
        foreach (var value in new[] { "sk-", "Bearer", "abcdef", "hidden-example", "id_rsa", "private", "alice" })
            Assert.DoesNotContain(value, page.GetRawText());
    }

    [TestMethod]
    public async Task BoundsWholeSerializedResultAndSignalsBothLimits()
    {
        for (var i = 0; i < 100; i++)
        {
            var row = Add(new string('a', 60) + i);
            row.ErrorCode = "transport.response_headers_reset";
            row.DurationMs = i;
        }
        await db.SaveChangesAsync();
        var one = await Read(new { limit = 1 });
        Assert.IsTrue(one.GetProperty("truncated").GetBoolean());
        Assert.AreEqual(99L, one.GetProperty("entries").EnumerateArray().Single().GetProperty("durationMs").GetInt64());

        var page = await Read(new { limit = 100 });
        Assert.IsTrue(page.GetProperty("truncated").GetBoolean());
        Assert.IsTrue(page.GetProperty("entries").GetArrayLength() is > 0 and < 100);
        Assert.IsLessThanOrEqualTo(16 * 1024, Encoding.UTF8.GetByteCount(page.GetRawText()));
    }

    [TestMethod]
    public async Task RejectsBadWindowsAndLimitsAndPropagatesStorageFailure()
    {
        foreach (var request in new object[] { new { limit = 0 }, new { limit = 101 }, new { component = " " },
                     new { fromUtc = now, toUtc = now }, new { fromUtc = now.AddHours(-25), toUtc = now } })
        {
            var error = await Assert.ThrowsExactlyAsync<HubException>(() => Read(request));
            Assert.AreEqual(HubError.InvalidRequest, error.Code);
        }
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE runtime_activity RENAME TO unavailable");
        await Assert.ThrowsExactlyAsync<SqliteException>(() => Read(new { }));
    }
}
