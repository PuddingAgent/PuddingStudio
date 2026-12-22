using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Services.Tasks;

/// <summary>WM-1 模块目录树（workspace_task_modules）存储约束测试。</summary>
[TestClass]
[DoNotParallelize]
[TestCategory("Component.PuddingPlatform")]
public sealed class TaskModuleStoreTests
{
    private string _root = null!;
    private PlatformDbContextFactory _factory = null!;
    private TaskModuleStore _store = null!;

    [TestInitialize]
    public async Task InitializeAsync()
    {
        _root = Path.Combine(Path.GetTempPath(), "PuddingAgent", "task-module-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        var options = new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlite($"Data Source={Path.Combine(_root, "platform.db")};Default Timeout=10")
            .Options;
        _factory = new PlatformDbContextFactory(options);
        await using var db = await _factory.CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();
        _store = new TaskModuleStore(_factory, TimeProvider.System);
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
    public async Task Create_AutoAppendsSiblingSortOrder_AndListIsSorted()
    {
        var a = await _store.CreateAsync("ws", "任务管理");
        var b = await _store.CreateAsync("ws", "前端视图");
        var child = await _store.CreateAsync("ws", "概览页", parentModuleId: a.ModuleId);

        Assert.AreEqual(1, a.SortOrder);
        Assert.AreEqual(2, b.SortOrder);
        Assert.AreEqual(1, child.SortOrder, "子模块排序按同级兄弟计算，不受根节点影响。");
        Assert.AreEqual(a.ModuleId, child.ParentModuleId);

        // 扁平列表：全局按 SortOrder 升序、同序按创建时间（根 A=1、子=1、根 B=2）。
        var list = await _store.ListAsync("ws");
        Assert.HasCount(3, list);
        CollectionAssert.AreEqual(
            new[] { "任务管理", "概览页", "前端视图" },
            list.Select(item => item.Name).ToArray());
    }

    [TestMethod]
    public async Task Create_MissingParent_ThrowsParentNotFound()
    {
        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => _store.CreateAsync("ws", "孤儿", parentModuleId: "missing-parent"));
        Assert.AreEqual(TaskModuleRules.ParentNotFound, ex.Message);
    }

    [TestMethod]
    public async Task Create_BeyondMaxDepth_ThrowsDepthExceeded()
    {
        var parentId = (string?)null;
        for (var depth = 1; depth <= TaskModuleRules.MaxDepth; depth++)
        {
            parentId = (await _store.CreateAsync("ws", $"L{depth}", parentModuleId: parentId)).ModuleId;
        }

        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => _store.CreateAsync("ws", "L6", parentModuleId: parentId));
        Assert.AreEqual(TaskModuleRules.DepthExceeded, ex.Message);
    }

    [TestMethod]
    public async Task Update_ReparentToOwnDescendant_ThrowsCycle()
    {
        var root = await _store.CreateAsync("ws", "root");
        var child = await _store.CreateAsync("ws", "child", parentModuleId: root.ModuleId);

        var ex1 = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => _store.UpdateAsync("ws", root.ModuleId, changeParent: true, parentModuleId: child.ModuleId));
        Assert.AreEqual(TaskModuleRules.Cycle, ex1.Message);

        var ex2 = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => _store.UpdateAsync("ws", root.ModuleId, changeParent: true, parentModuleId: root.ModuleId));
        Assert.AreEqual(TaskModuleRules.Cycle, ex2.Message);
    }

    [TestMethod]
    public async Task Update_ReparentSubtreeTooDeep_ThrowsDepthExceeded()
    {
        // 链 L1..L4，再建子树 S1→S2（高 2）。把 S1 挂到 L4 下深度 = 4 + 2 = 6 > 5。
        var l1 = await _store.CreateAsync("ws", "L1");
        var l2 = await _store.CreateAsync("ws", "L2", parentModuleId: l1.ModuleId);
        var l3 = await _store.CreateAsync("ws", "L3", parentModuleId: l2.ModuleId);
        var l4 = await _store.CreateAsync("ws", "L4", parentModuleId: l3.ModuleId);
        var s1 = await _store.CreateAsync("ws", "S1");
        await _store.CreateAsync("ws", "S2", parentModuleId: s1.ModuleId);

        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => _store.UpdateAsync("ws", s1.ModuleId, changeParent: true, parentModuleId: l4.ModuleId));
        Assert.AreEqual(TaskModuleRules.DepthExceeded, ex.Message);
    }

    [TestMethod]
    public async Task Update_ValidReparentAndClearParent_Works()
    {
        var a = await _store.CreateAsync("ws", "A");
        var b = await _store.CreateAsync("ws", "B");
        var child = await _store.CreateAsync("ws", "C", parentModuleId: a.ModuleId);

        var moved = await _store.UpdateAsync("ws", child.ModuleId, changeParent: true, parentModuleId: b.ModuleId);
        Assert.AreEqual(b.ModuleId, moved.ParentModuleId);

        var promoted = await _store.UpdateAsync("ws", child.ModuleId, changeParent: true, parentModuleId: null);
        Assert.IsNull(promoted.ParentModuleId);

        var renamed = await _store.UpdateAsync("ws", child.ModuleId, name: "  重命名  ");
        Assert.AreEqual("重命名", renamed.Name);
    }

    [TestMethod]
    public async Task Update_UnknownModule_ThrowsNotFound()
    {
        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => _store.UpdateAsync("ws", "nope", name: "x"));
        Assert.AreEqual(TaskModuleRules.NotFound, ex.Message);
    }

    [TestMethod]
    public async Task Delete_WithChildren_ThrowsHasChildren_LeafDeletes()
    {
        var root = await _store.CreateAsync("ws", "root");
        var leaf = await _store.CreateAsync("ws", "leaf", parentModuleId: root.ModuleId);

        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => _store.DeleteAsync("ws", root.ModuleId));
        Assert.AreEqual(TaskModuleRules.HasChildren, ex.Message);

        Assert.IsTrue(await _store.DeleteAsync("ws", leaf.ModuleId));
        Assert.IsFalse(await _store.DeleteAsync("ws", leaf.ModuleId), "重复删除返回 false。");
        Assert.IsTrue(await _store.DeleteAsync("ws", root.ModuleId));
    }

    [TestMethod]
    public async Task Delete_WithAttachedTask_ThrowsHasTasks()
    {
        var module = await _store.CreateAsync("ws", "有任务的模块");
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.WorkspaceTasks.Add(new WorkspaceTaskEntity
            {
                TaskId = "task-in-module",
                WorkspaceId = "ws",
                Title = "t",
                Status = 0,
                Priority = 0,
                ExecutionWindow = 0,
                SortOrder = 1,
                Version = 1,
                CreatedAtUtc = DateTimeOffset.UtcNow,
                UpdatedAtUtc = DateTimeOffset.UtcNow,
                ModuleId = module.ModuleId,
            });
            await db.SaveChangesAsync();
        }

        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => _store.DeleteAsync("ws", module.ModuleId));
        Assert.AreEqual(TaskModuleRules.HasTasks, ex.Message);
    }

    [TestMethod]
    public async Task NameValidation_AndScopesRoundTrip()
    {
        var ex1 = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => _store.CreateAsync("ws", "   "));
        Assert.AreEqual(TaskModuleRules.NameRequired, ex1.Message);

        var ex2 = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => _store.CreateAsync("ws", new string('长', TaskModuleRules.MaxNameLength + 1)));
        Assert.AreEqual(TaskModuleRules.NameTooLong, ex2.Message);

        var created = await _store.CreateAsync(
            "ws",
            " 带写入范围 ",
            icon: "folder",
            defaultWriteScopes: [" Source/A ", "Source/B", "source/a", ""]);
        Assert.AreEqual("带写入范围", created.Name);
        Assert.AreEqual("folder", created.Icon);
        CollectionAssert.AreEqual(
            new[] { "Source/A", "Source/B" },
            created.DefaultWriteScopes.ToArray());

        var fetched = await _store.GetAsync("ws", created.ModuleId);
        CollectionAssert.AreEqual(
            new[] { "Source/A", "Source/B" },
            fetched!.DefaultWriteScopes.ToArray());
    }

    [TestMethod]
    public async Task List_IsWorkspaceScoped()
    {
        await _store.CreateAsync("ws-a", "A 的模块");
        await _store.CreateAsync("ws-b", "B 的模块");

        var listA = await _store.ListAsync("ws-a");
        Assert.HasCount(1, listA);
        Assert.AreEqual("A 的模块", listA[0].Name);
        Assert.IsNull(await _store.GetAsync("ws-b", listA[0].ModuleId));
    }
}
