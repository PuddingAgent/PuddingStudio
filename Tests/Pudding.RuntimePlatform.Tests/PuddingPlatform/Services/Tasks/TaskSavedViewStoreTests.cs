using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Services.Tasks;

/// <summary>WM-1 收藏视图（workspace_saved_task_views）存储约束测试。</summary>
[TestClass]
[DoNotParallelize]
[TestCategory("Component.PuddingPlatform")]
public sealed class TaskSavedViewStoreTests
{
    private string _root = null!;
    private PlatformDbContextFactory _factory = null!;
    private TaskSavedViewStore _store = null!;

    [TestInitialize]
    public async Task InitializeAsync()
    {
        _root = Path.Combine(Path.GetTempPath(), "PuddingAgent", "task-saved-view-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        var options = new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlite($"Data Source={Path.Combine(_root, "platform.db")};Default Timeout=10")
            .Options;
        _factory = new PlatformDbContextFactory(options);
        await using var db = await _factory.CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();
        await WorkspaceTaskSchemaBootstrapper.EnsureCreatedAsync(db);
        _store = new TaskSavedViewStore(_factory, TimeProvider.System);
    }

    [TestCleanup]
    public void Cleanup()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [TestMethod]
    public async Task Create_List_Get_AreSortedAndIsolatedByOwnerAndWorkspace()
    {
        var first = await _store.CreateAsync("ws", "alice", "我的缺陷", """{"workItemKind":"defect"}""");
        var second = await _store.CreateAsync("ws", "alice", "高优", """{"priority":["p0"]}""");
        await _store.CreateAsync("ws", "bob", "bob 的视图", "{}");
        await _store.CreateAsync("ws2", "alice", "other-ws", "{}");

        Assert.AreEqual(1, first.SortOrder);
        Assert.AreEqual(2, second.SortOrder);
        Assert.AreEqual("""{"workItemKind":"defect"}""", first.FilterJson);

        var aliceViews = await _store.ListAsync("ws", "alice");
        CollectionAssert.AreEqual(new[] { "我的缺陷", "高优" }, aliceViews.Select(v => v.Name).ToArray());
        var bobViews = await _store.ListAsync("ws", "bob");
        Assert.AreEqual("bob 的视图", bobViews.Single().Name);
        Assert.AreEqual("bob", bobViews.Single().OwnerId);

        Assert.AreEqual("我的缺陷", (await _store.GetAsync("ws", first.ViewId))!.Name);
        Assert.IsNull(await _store.GetAsync("ws", "missing"));
        Assert.IsNull(await _store.GetAsync("ws2", first.ViewId));
    }

    [TestMethod]
    public async Task Create_RejectsInvalidFieldsAndDuplicateName()
    {
        var emptyOwner = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => _store.CreateAsync("ws", "  ", "v", "{}"));
        Assert.AreEqual(TaskSavedViewRules.OwnerRequired, emptyOwner.Message);

        var emptyName = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => _store.CreateAsync("ws", "alice", "  ", "{}"));
        Assert.AreEqual(TaskSavedViewRules.NameRequired, emptyName.Message);

        var tooLong = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => _store.CreateAsync("ws", "alice", new string('x', TaskSavedViewRules.MaxNameLength + 1), "{}"));
        Assert.AreEqual(TaskSavedViewRules.NameTooLong, tooLong.Message);

        var emptyFilter = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => _store.CreateAsync("ws", "alice", "v", "  "));
        Assert.AreEqual(TaskSavedViewRules.FilterRequired, emptyFilter.Message);

        var badJson = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => _store.CreateAsync("ws", "alice", "v", "{not-json"));
        Assert.AreEqual(TaskSavedViewRules.FilterInvalidJson, badJson.Message);

        await _store.CreateAsync("ws", "alice", "MyView", "{}");
        var duplicate = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => _store.CreateAsync("ws", "alice", "myview", "{}"));
        Assert.AreEqual(TaskSavedViewRules.NameDuplicate, duplicate.Message);

        // 不同 owner 可以同名
        var bobSame = await _store.CreateAsync("ws", "bob", "MyView", "{}");
        Assert.AreEqual("bob", bobSame.OwnerId);
    }

    [TestMethod]
    public async Task Update_IsPartial_ChecksDuplicate_AndNotFound()
    {
        var first = await _store.CreateAsync("ws", "alice", "视图一", "{}");
        await _store.CreateAsync("ws", "alice", "视图二", "{}");

        var updated = await _store.UpdateAsync("ws", first.ViewId, name: "视图一改", sortOrder: 9);
        Assert.AreEqual("视图一改", updated.Name);
        Assert.AreEqual(9, updated.SortOrder);
        Assert.AreEqual("{}", updated.FilterJson);

        var filterUpdated = await _store.UpdateAsync("ws", first.ViewId, filterJson: """{"status":"Ready"}""");
        Assert.AreEqual("""{"status":"Ready"}""", filterUpdated.FilterJson);
        Assert.AreEqual("视图一改", filterUpdated.Name);

        var dup = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => _store.UpdateAsync("ws", first.ViewId, name: "视图二"));
        Assert.AreEqual(TaskSavedViewRules.NameDuplicate, dup.Message);

        var missing = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => _store.UpdateAsync("ws", "missing", name: "x"));
        Assert.AreEqual(TaskSavedViewRules.NotFound, missing.Message);
    }

    [TestMethod]
    public async Task Delete_ReturnsTrueOnce_ThenFalse()
    {
        var created = await _store.CreateAsync("ws", "alice", "待删", "{}");
        Assert.IsTrue(await _store.DeleteAsync("ws", created.ViewId));
        Assert.IsFalse(await _store.DeleteAsync("ws", created.ViewId));
        Assert.AreEqual(0, (await _store.ListAsync("ws", "alice")).Count);
    }

    [TestMethod]
    public async Task UniqueIndex_EnforcesCaseInsensitiveUniqueness_AtDatabaseLevel()
    {
        await _store.CreateAsync("ws", "alice", "FocusView", "{}");

        await using var db = await _factory.CreateDbContextAsync();
        var ex = await Assert.ThrowsExactlyAsync<SqliteException>(() =>
            db.Database.ExecuteSqlRawAsync("""
                INSERT INTO workspace_saved_task_views
                    (view_id, workspace_id, owner_id, name, filter_json, sort_order, created_at_utc, updated_at_utc)
                VALUES
                    ('dup-1', 'ws', 'alice', 'focusview', '{{}}', 2, '2026-12-22T00:00:00Z', '2026-12-22T00:00:00Z')
                """));
        Assert.AreEqual(19, ex.SqliteErrorCode);
    }

    [TestMethod]
    public async Task ConcurrentCreate_TranslatesUniqueConstraint_ToNameDuplicate()
    {
        var tasks = new[] { "RaceView", "raceview", "RACEVIEW", "RaceView" }
            .Select(name => Task.Run(async () =>
            {
                try
                {
                    await _store.CreateAsync("ws", "alice", name, "{}");
                    return (Ok: true, Code: (string?)null);
                }
                catch (InvalidOperationException ex)
                {
                    return (Ok: false, Code: ex.Message);
                }
            }))
            .ToArray();

        var results = await Task.WhenAll(tasks);
        Assert.AreEqual(1, results.Count(r => r.Ok));
        foreach (var failed in results.Where(r => !r.Ok))
        {
            Assert.AreEqual(TaskSavedViewRules.NameDuplicate, failed.Code);
        }
    }
}
