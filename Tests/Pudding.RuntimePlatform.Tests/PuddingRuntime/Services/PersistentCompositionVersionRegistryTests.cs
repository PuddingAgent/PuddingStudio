using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

using PuddingCode.Runtime;
using PuddingMemoryEngine.Data;
using PuddingRuntime.Services;

namespace PuddingRuntimeTests.Services;

[TestClass]
[TestCategory("Component.PuddingRuntime")]
public sealed class PersistentCompositionVersionRegistryTests
{
    private SqliteConnection? _connection;
    private IDbContextFactory<MemoryDbContext>? _factory;
    private SqliteCompositionStore? _store;

    [TestInitialize]
    public void SetUp()
    {
        // in-memory SQLite：连接必须保持打开，否则每次新建连接都会得到空库。
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();

        var options = new DbContextOptionsBuilder<MemoryDbContext>()
            .UseSqlite(_connection)
            .Options;

        _factory = new PooledDbContextFactory<MemoryDbContext>(options);
        using (var db = _factory.CreateDbContext())
        {
            db.Database.EnsureCreated();
        }

        _store = new SqliteCompositionStore(_factory);
    }

    [TestCleanup]
    public void TearDown()
    {
        _connection?.Dispose();
        _connection = null;
        _factory = null;
        _store = null;
    }

    private PersistentCompositionVersionRegistry NewRegistry(ICompositionStore? store) => new(store);

    /// <summary>
    /// 轮询等待写穿失败被观测到（C01-B AC7：失败不得静默，写穿为异步 fire-and-forget）。
    /// </summary>
    private static async Task WaitForWriteThroughFailureAsync(
        PersistentCompositionVersionRegistry registry,
        int timeoutMs = 3000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (registry.WriteThroughFailureCount == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(20);

        Assert.IsTrue(
            registry.WriteThroughFailureCount > 0,
            $"写穿失败必须在 {timeoutMs}ms 内计入 WriteThroughFailureCount（AC7：失败可观察）");
    }

    /// <summary>轮询等待 store 中 session 记录数达到 expected（写穿为异步 fire-and-forget）。</summary>
    private static async Task<IReadOnlyList<SessionCompositionRecord>> WaitForCountAsync(
        ICompositionStore store,
        string sessionId,
        int expected,
        int timeoutMs = 3000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            var records = await store.LoadAsync(sessionId);
            if (records.Count >= expected)
                return records;
            await Task.Delay(20);
        }

        Assert.Fail($"store 未在 {timeoutMs}ms 内收到 {expected} 条 composition 记录（实际：{(await store.LoadAsync(sessionId)).Count}）。");
        return Array.Empty<SessionCompositionRecord>();
    }

    // ── 写穿：版本变更 → store 收到 append 记录 ──────────

    [TestMethod]
    public async Task Observe_FirstVersion_WriteThroughPersistsRecord()
    {
        var registry = NewRegistry(_store);
        var toolIds = new[] { "search_tools", "file_read" };

        var observation = registry.Observe("session-wt", "sys-hash-1", "tool-hash-1", toolIds, permissionEpoch: 2);

        var records = await WaitForCountAsync(_store!, "session-wt", 1);
        var record = records[0];
        Assert.AreEqual(1, observation.Revision);
        Assert.AreEqual("initial", observation.ChangeReason);
        Assert.AreEqual(1, record.CompositionVersion);
        Assert.AreEqual("session-wt", record.SessionId);
        Assert.AreEqual("sys-hash-1", record.SystemPromptHash);
        Assert.AreEqual("tool-hash-1", record.ToolSpecHash);
        Assert.AreEqual(
            CompositionSnapshot.ComputePrefixHash("sys-hash-1", "tool-hash-1"),
            record.PrefixHash);
        Assert.IsNull(record.SkillManifestHash);
        Assert.IsNull(record.CanonicalSystemPrefixHash);
        Assert.AreEqual(PrefixCacheSnapshotBuilder.Version, record.SerializationVersion);
        Assert.AreEqual(2, record.PermissionEpoch);
        Assert.AreEqual("initial", record.ChangeReason);
        CollectionAssert.AreEqual(toolIds, record.ToolIds.ToArray());
    }

    [TestMethod]
    public async Task Observe_WithSkillManifestHash_PersistsManifestHash()
    {
        var registry = NewRegistry(_store);
        var toolIds = new[] { "search_tools", "file_read" };

        registry.Observe(
            "session-mh",
            "sys-hash-1",
            "tool-hash-1",
            toolIds,
            permissionEpoch: 0,
            skillManifestHash: "skill-manifest-hash-1");

        var records = await WaitForCountAsync(_store!, "session-mh", 1);
        var record = records[0];
        Assert.AreEqual("skill-manifest-hash-1", record.SkillManifestHash);
        CollectionAssert.AreEqual(toolIds, record.ToolIds.ToArray());
    }

    [TestMethod]
    public async Task Observe_CompositionChange_AppendsSecondVersion()
    {
        var registry = NewRegistry(_store);
        registry.Observe("session-wt", "sys-hash-1", "tool-hash-1");

        var changed = registry.Observe("session-wt", "sys-hash-2", "tool-hash-1");

        var records = await WaitForCountAsync(_store!, "session-wt", 2);
        Assert.AreEqual(2, changed.Revision);
        Assert.AreEqual("system_prompt_changed", changed.ChangeReason);
        CollectionAssert.AreEqual(
            new long[] { 1, 2 },
            records.Select(r => r.CompositionVersion).ToArray());
        Assert.AreEqual("sys-hash-2", records[1].SystemPromptHash);
    }

    // ── 相同内容复用 ContentId：revision 仍递增，每个 revision 一次提交 ──

    [TestMethod]
    public async Task Observe_SameHash_ReusesContentId_ButCommitsPerRevision()
    {
        var registry = NewRegistry(_store);
        var toolIds = new[] { "search_tools", "file_read", "file_write" };

        var first = registry.Observe("session-hit", "sys-hash-1", "tool-hash-1", toolIds);
        await WaitForCountAsync(_store!, "session-hit", 1);

        var second = registry.Observe("session-hit", "sys-hash-1", "tool-hash-1", toolIds);
        Assert.AreEqual(1, first.Revision);
        Assert.AreEqual(2, second.Revision, "C01-B：revision 每次观测递增（不复用）。");
        Assert.AreEqual(first.ContentId, second.ContentId, "相同内容 ⇒ ContentId 复用（内容身份维度）。");
        Assert.AreEqual("none", second.ChangeReason);

        // 每个 revision 都是一次独立提交（内容可复用 ≠ revision 可复用）。
        var records = await WaitForCountAsync(_store!, "session-hit", 2);
        Assert.AreEqual(2, records.Count, "两个 revision 各有一条提交记录（不复用 revision）。");
    }

    // ── 无 store：降级纯内存，不抛 ──────────────────────

    [TestMethod]
    public void Observe_NoStore_DegradesToInMemory_NoThrow()
    {
        var registry = NewRegistry(store: null);

        var first = registry.Observe("session-ns", "sys-hash-1", "tool-hash-1", new[] { "a" }, 1);
        var same = registry.Observe("session-ns", "sys-hash-1", "tool-hash-1");
        var changed = registry.Observe("session-ns", "sys-hash-2", "tool-hash-1");

        Assert.AreEqual(1, first.Revision);
        Assert.AreEqual("initial", first.ChangeReason);
        Assert.AreEqual(2, same.Revision, "C01-B：revision 不复用，每次观测递增。");
        Assert.AreEqual("none", same.ChangeReason);
        Assert.AreEqual(3, changed.Revision);
        Assert.AreEqual("system_prompt_changed", changed.ChangeReason);
    }

    // ── 写穿失败（AppendAsync 抛异常 / 返回 Unavailable）：不阻断 Observe，但必须可观察（AC7）──

    [TestMethod]
    public async Task Observe_StoreThrows_DoesNotPropagate_ButIsObservable()
    {
        var failingStore = new ThrowingCompositionStore();
        var registry = NewRegistry(failingStore);

        var observation = registry.Observe("session-err", "sys-hash-1", "tool-hash-1");

        // C01-B AC7：写穿失败不得静默降级为「纯内存继续」——Observe 热路径仍不抛，
        // 但失败必须可观察：失败计数递增 + 最近提交结果为可重试 Unavailable。
        Assert.AreEqual(1, observation.Revision);
        Assert.AreEqual("initial", observation.ChangeReason);

        await WaitForWriteThroughFailureAsync(registry);
        var last = registry.TryGetLastCommitResult("session-err");
        Assert.IsTrue(
            last is { Outcome: CompositionAppendOutcome.Unavailable },
            "写穿异常必须以 Unavailable（可重试）暴露，不得静默降级为纯内存");
        StringAssert.Contains(
            last!.Value.FailureReason,
            CompositionAppendResult.UnavailableErrorCode,
            "对外语义必须是可重试 composition_commit_unavailable");
    }

    [TestMethod]
    public async Task Observe_StoreReturnsFalse_DoesNotPropagate_ButIsObservable()
    {
        var rejectingStore = new RejectingCompositionStore();
        var registry = NewRegistry(rejectingStore);

        var observation = registry.Observe("session-rej", "sys-hash-1", "tool-hash-1");

        Assert.AreEqual(1, observation.Revision);
        Assert.AreEqual("initial", observation.ChangeReason);

        await WaitForWriteThroughFailureAsync(registry);
        var last = registry.TryGetLastCommitResult("session-rej");
        Assert.IsTrue(
            last is { Outcome: CompositionAppendOutcome.Unavailable },
            "store 拒绝写入必须以 Unavailable（可重试）暴露，不得伪装已提交");
        Assert.IsFalse(last!.Value.IsCommitted, "未提交不得伪装为已提交（AC7：不得静默发出未提交形状）");
    }

    // ── 双 session 相互独立写穿 ─────────────────────────

    [TestMethod]
    public async Task Observe_TwoSessions_WriteThroughIndependently()
    {
        var registry = NewRegistry(_store);

        registry.Observe("session-a", "sys-hash-1", "tool-hash-1", new[] { "a" });
        registry.Observe("session-b", "sys-hash-1", "tool-hash-1", new[] { "b" });

        var recordsA = await WaitForCountAsync(_store!, "session-a", 1);
        var recordsB = await WaitForCountAsync(_store!, "session-b", 1);
        Assert.AreEqual(1, recordsA[0].CompositionVersion);
        Assert.AreEqual(1, recordsB[0].CompositionVersion);
        CollectionAssert.AreEqual(new[] { "a" }, recordsA[0].ToolIds.ToArray());
        CollectionAssert.AreEqual(new[] { "b" }, recordsB[0].ToolIds.ToArray());
    }

    // ── 测试替身 ───────────────────────────────────────

    private sealed class ThrowingCompositionStore : ICompositionStore
    {
        public Task<SessionCompositionRecord?> GetLatestAsync(string sessionId, CancellationToken ct = default)
            => Task.FromResult<SessionCompositionRecord?>(null);

        public Task<CompositionAppendResult> AppendAsync(SessionCompositionRecord record, long expectedRevision, CancellationToken ct = default)
            => throw new InvalidOperationException("store down");

        public Task<IReadOnlyList<SessionCompositionRecord>> LoadAsync(string sessionId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<SessionCompositionRecord>>(Array.Empty<SessionCompositionRecord>());
    }

    private sealed class RejectingCompositionStore : ICompositionStore
    {
        public Task<SessionCompositionRecord?> GetLatestAsync(string sessionId, CancellationToken ct = default)
            => Task.FromResult<SessionCompositionRecord?>(null);

        public Task<CompositionAppendResult> AppendAsync(SessionCompositionRecord record, long expectedRevision, CancellationToken ct = default)
            => Task.FromResult(CompositionAppendResult.Unavailable("append rejected by store"));

        public Task<IReadOnlyList<SessionCompositionRecord>> LoadAsync(string sessionId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<SessionCompositionRecord>>(Array.Empty<SessionCompositionRecord>());
    }
}
