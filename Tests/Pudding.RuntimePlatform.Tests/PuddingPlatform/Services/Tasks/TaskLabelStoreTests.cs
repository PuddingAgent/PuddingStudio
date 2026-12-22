using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Services.Tasks;

/// <summary>WM-1 彩色标签（workspace_task_labels + links）存储约束测试。</summary>
[TestClass]
[DoNotParallelize]
[TestCategory("Component.PuddingPlatform")]
public sealed class TaskLabelStoreTests
{
    private string _root = null!;
    private PlatformDbContextFactory _factory = null!;
    private TaskLabelStore _store = null!;

    [TestInitialize]
    public async Task InitializeAsync()
    {
        _root = Path.Combine(Path.GetTempPath(), "PuddingAgent", "task-label-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        var options = new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlite($"Data Source={Path.Combine(_root, "platform.db")};Default Timeout=10")
            .Options;
        _factory = new PlatformDbContextFactory(options);
        await using var db = await _factory.CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();
        _store = new TaskLabelStore(_factory, TimeProvider.System);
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

    private async Task SeedTaskAsync(string workspaceId, string taskId)
    {
        await using var db = await _factory.CreateDbContextAsync();
        db.WorkspaceTasks.Add(new WorkspaceTaskEntity
        {
            TaskId = taskId,
            WorkspaceId = workspaceId,
            Title = "t",
            Status = 0,
            Priority = 0,
            ExecutionWindow = 0,
            SortOrder = 1,
            Version = 1,
            CreatedAtUtc = DateTimeOffset.UtcNow,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    [TestMethod]
    public async Task Create_AutoAppendsSortOrder_DefaultsColor_AndListIsSorted()
    {
        var a = await _store.CreateAsync("ws", "安全红线", colorToken: "red");
        var b = await _store.CreateAsync("ws", "前端 UI");

        Assert.AreEqual(1, a.SortOrder);
        Assert.AreEqual(2, b.SortOrder);
        Assert.AreEqual("red", a.ColorToken);
        Assert.AreEqual(TaskLabelRules.DefaultColorToken, b.ColorToken, "未指定颜色时默认灰色。");

        var list = await _store.ListAsync("ws");
        Assert.HasCount(2, list);
        Assert.AreEqual("安全红线", list[0].Name);
        Assert.AreEqual("前端 UI", list[1].Name);
    }

    [TestMethod]
    public async Task Create_DuplicateNameCaseInsensitive_ThrowsNameDuplicate()
    {
        await _store.CreateAsync("ws", "Frontend");

        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => _store.CreateAsync("ws", "  frontend "));
        Assert.AreEqual(TaskLabelRules.NameDuplicate, ex.Message);
    }

    [TestMethod]
    public async Task Create_BlankOrTooLongName_Throws()
    {
        var blank = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => _store.CreateAsync("ws", "   "));
        Assert.AreEqual(TaskLabelRules.NameRequired, blank.Message);

        var tooLong = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => _store.CreateAsync("ws", new string('x', TaskLabelRules.MaxNameLength + 1)));
        Assert.AreEqual(TaskLabelRules.NameTooLong, tooLong.Message);
    }

    [TestMethod]
    public async Task Create_InvalidColor_ThrowsColorInvalid_UppercaseNormalized()
    {
        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => _store.CreateAsync("ws", "A", colorToken: "neon"));
        Assert.AreEqual(TaskLabelRules.ColorInvalid, ex.Message);

        var upper = await _store.CreateAsync("ws", "B", colorToken: "RED");
        Assert.AreEqual("red", upper.ColorToken);
    }

    [TestMethod]
    public async Task Update_NameColorSort_Works_AndDuplicateOrUnknownRejected()
    {
        var a = await _store.CreateAsync("ws", "A", colorToken: "blue");
        await _store.CreateAsync("ws", "B");

        var updated = await _store.UpdateAsync("ws", a.LabelId, name: "  A2  ", colorToken: "green", sortOrder: 9);
        Assert.AreEqual("A2", updated.Name);
        Assert.AreEqual("green", updated.ColorToken);
        Assert.AreEqual(9, updated.SortOrder);

        var dup = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => _store.UpdateAsync("ws", a.LabelId, name: "b"));
        Assert.AreEqual(TaskLabelRules.NameDuplicate, dup.Message);

        var missing = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => _store.UpdateAsync("ws", "nope", name: "x"));
        Assert.AreEqual(TaskLabelRules.NotFound, missing.Message);
    }

    [TestMethod]
    public async Task Delete_RemovesTaskLinks_AndReturnsFalseWhenMissing()
    {
        await SeedTaskAsync("ws", "task-1");
        var label = await _store.CreateAsync("ws", "回归退化");
        await _store.SetTaskLabelsAsync("ws", "task-1", [label.LabelId]);

        Assert.IsTrue(await _store.DeleteAsync("ws", label.LabelId));
        Assert.IsFalse(await _store.DeleteAsync("ws", label.LabelId), "重复删除返回 false。");

        var remaining = await _store.ListForTaskAsync("ws", "task-1");
        Assert.AreEqual(0, remaining.Count, "删除标签必须清理任务关联。");
    }

    [TestMethod]
    public async Task SetTaskLabels_ReplacesIdempotently_AndListsSorted()
    {
        await SeedTaskAsync("ws", "task-1");
        var a = await _store.CreateAsync("ws", "A");
        var b = await _store.CreateAsync("ws", "B");

        var first = await _store.SetTaskLabelsAsync("ws", "task-1", [b.LabelId, a.LabelId, b.LabelId]);
        Assert.AreEqual(2, first.Count, "重复 labelId 去重。");
        Assert.AreEqual("A", first[0].Name);
        Assert.AreEqual("B", first[1].Name);

        var second = await _store.SetTaskLabelsAsync("ws", "task-1", [b.LabelId]);
        Assert.AreEqual(1, second.Count);
        Assert.AreEqual("B", second[0].Name);
        Assert.AreEqual(1, (await _store.ListForTaskAsync("ws", "task-1")).Count);

        var cleared = await _store.SetTaskLabelsAsync("ws", "task-1", []);
        Assert.AreEqual(0, cleared.Count);
        Assert.AreEqual(0, (await _store.ListForTaskAsync("ws", "task-1")).Count);
    }

    [TestMethod]
    public async Task SetTaskLabels_MissingTaskOrForeignLabel_FailsClosed()
    {
        await SeedTaskAsync("ws", "task-1");
        var foreign = await _store.CreateAsync("other-ws", "外区标签");

        var missingTask = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => _store.SetTaskLabelsAsync("ws", "no-task", []));
        Assert.AreEqual(TaskLabelRules.TaskNotFound, missingTask.Message);

        var missingLabel = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => _store.SetTaskLabelsAsync("ws", "task-1", [foreign.LabelId]));
        Assert.AreEqual(TaskLabelRules.NotFound, missingLabel.Message);
    }

    [TestMethod]
    public async Task WorkspaceIsolation_NameCanRepeatAcrossWorkspaces()
    {
        var a = await _store.CreateAsync("ws-a", "安全红线");
        var b = await _store.CreateAsync("ws-b", "安全红线");

        Assert.AreNotEqual(a.LabelId, b.LabelId);
        Assert.HasCount(1, await _store.ListAsync("ws-a"));
        Assert.HasCount(1, await _store.ListAsync("ws-b"));
        Assert.IsNull(await _store.GetAsync("ws-a", b.LabelId));
    }
}
