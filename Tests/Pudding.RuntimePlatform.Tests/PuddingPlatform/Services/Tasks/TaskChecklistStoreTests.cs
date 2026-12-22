using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Services.Tasks;

/// <summary>WM-1 结构化验收清单（workspace_task_checklist_items）存储约束测试。</summary>
[TestClass]
[DoNotParallelize]
[TestCategory("Component.PuddingPlatform")]
public sealed class TaskChecklistStoreTests
{
    private string _root = null!;
    private PlatformDbContextFactory _factory = null!;
    private TaskChecklistStore _store = null!;

    [TestInitialize]
    public async Task InitializeAsync()
    {
        _root = Path.Combine(Path.GetTempPath(), "PuddingAgent", "task-checklist-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        var options = new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlite($"Data Source={Path.Combine(_root, "platform.db")};Default Timeout=10")
            .Options;
        _factory = new PlatformDbContextFactory(options);
        await using var db = await _factory.CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();
        _store = new TaskChecklistStore(_factory, TimeProvider.System);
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

    private async Task SeedTaskAsync(string workspaceId, string taskId, string workItemKind = "task")
    {
        await using var db = await _factory.CreateDbContextAsync();
        db.WorkspaceTasks.Add(new WorkspaceTaskEntity
        {
            TaskId = taskId,
            WorkspaceId = workspaceId,
            Title = "t",
            WorkItemKind = workItemKind,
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
    public async Task Create_AutoAppendsSortOrder_DefaultsManualPending_AndListIsSorted()
    {
        await SeedTaskAsync("ws", "t1");

        var first = await _store.CreateAsync("ws", "t1", "第一条");
        var second = await _store.CreateAsync("ws", "t1", "第二条", checkKind: "auto_test");

        Assert.AreEqual(1, first.SortOrder);
        Assert.AreEqual("manual", first.CheckKind);
        Assert.AreEqual("pending", first.Status);
        Assert.AreEqual(2, second.SortOrder);
        Assert.AreEqual("auto_test", second.CheckKind);

        var list = await _store.ListAsync("ws", "t1");
        CollectionAssert.AreEqual(new[] { "第一条", "第二条" }, list.Select(i => i.Title).ToArray());
    }

    [TestMethod]
    public async Task Create_TaskMissing_ThrowsTaskNotFound()
    {
        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => _store.CreateAsync("ws", "missing", "标题"));
        Assert.AreEqual(TaskChecklistRules.TaskNotFound, ex.Message);
    }

    [TestMethod]
    public async Task Create_InvalidInput_ThrowsStableCodes()
    {
        await SeedTaskAsync("ws", "t1");

        var empty = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => _store.CreateAsync("ws", "t1", "   "));
        Assert.AreEqual(TaskChecklistRules.TitleRequired, empty.Message);

        var tooLong = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => _store.CreateAsync("ws", "t1", new string('x', TaskChecklistRules.MaxTitleLength + 1)));
        Assert.AreEqual(TaskChecklistRules.TitleTooLong, tooLong.Message);

        var badKind = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => _store.CreateAsync("ws", "t1", "标题", checkKind: "magic"));
        Assert.AreEqual(TaskChecklistRules.KindInvalid, badKind.Message);
    }

    [TestMethod]
    public async Task Update_IsPartial_AndUnknownItemThrowsItemNotFound()
    {
        await SeedTaskAsync("ws", "t1");
        var created = await _store.CreateAsync("ws", "t1", "原标题", checkKind: "manual");

        var updated = await _store.UpdateAsync("ws", "t1", created.ItemId, title: "新标题");
        Assert.AreEqual("新标题", updated.Title);
        Assert.AreEqual("manual", updated.CheckKind);
        Assert.AreEqual(created.SortOrder, updated.SortOrder);
        Assert.IsTrue(updated.UpdatedAtUtc >= created.UpdatedAtUtc);

        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => _store.UpdateAsync("ws", "t1", "missing", title: "x"));
        Assert.AreEqual(TaskChecklistRules.ItemNotFound, ex.Message);
    }

    [TestMethod]
    public async Task Delete_ReturnsTrueOnce_ThenFalse()
    {
        await SeedTaskAsync("ws", "t1");
        var created = await _store.CreateAsync("ws", "t1", "待删除");

        Assert.IsTrue(await _store.DeleteAsync("ws", "t1", created.ItemId));
        Assert.IsFalse(await _store.DeleteAsync("ws", "t1", created.ItemId));
        Assert.AreEqual(0, (await _store.ListAsync("ws", "t1")).Count);
    }

    [TestMethod]
    public async Task SetStatus_PassedStampsEvidence_PendingClearsIt()
    {
        await SeedTaskAsync("ws", "t1");
        var created = await _store.CreateAsync("ws", "t1", "回归测试可变异取红", checkKind: "auto_test");

        var passed = await _store.SetStatusAsync(
            "ws", "t1", created.ItemId, "passed", evidenceRef: "abc1234", verifiedBy: "verifier-1");
        Assert.AreEqual("passed", passed.Status);
        Assert.AreEqual("abc1234", passed.EvidenceRef);
        Assert.AreEqual("verifier-1", passed.VerifiedBy);
        Assert.IsNotNull(passed.VerifiedAtUtc);

        // 未传 evidence/verifiedBy 时保留原值（status 转换不丢证据）。
        var failed = await _store.SetStatusAsync("ws", "t1", created.ItemId, "failed");
        Assert.AreEqual("failed", failed.Status);
        Assert.AreEqual("abc1234", failed.EvidenceRef);
        Assert.AreEqual("verifier-1", failed.VerifiedBy);

        var reset = await _store.SetStatusAsync("ws", "t1", created.ItemId, "pending");
        Assert.AreEqual("pending", reset.Status);
        Assert.IsNull(reset.EvidenceRef);
        Assert.IsNull(reset.VerifiedBy);
        Assert.IsNull(reset.VerifiedAtUtc);
    }

    [TestMethod]
    public async Task SetStatus_InvalidStatus_ThrowsStatusInvalid()
    {
        await SeedTaskAsync("ws", "t1");
        var created = await _store.CreateAsync("ws", "t1", "条目");

        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => _store.SetStatusAsync("ws", "t1", created.ItemId, "done"));
        Assert.AreEqual(TaskChecklistRules.StatusInvalid, ex.Message);
    }

    [TestMethod]
    public async Task SeedDefaults_UsesWorkItemKindTemplates_AndIsIdempotent()
    {
        await SeedTaskAsync("ws", "defect-1", workItemKind: "defect");
        await SeedTaskAsync("ws", "req-1", workItemKind: "requirement");
        await SeedTaskAsync("ws", "issue-1", workItemKind: "issue");
        await SeedTaskAsync("ws", "task-1", workItemKind: "task");

        var defect = await _store.SeedDefaultsAsync("ws", "defect-1");
        Assert.AreEqual(3, defect.Count);
        Assert.AreEqual("auto_test", defect[0].CheckKind);
        Assert.IsTrue(defect.All(i => i.Status == "pending"));

        var requirement = await _store.SeedDefaultsAsync("ws", "req-1");
        Assert.AreEqual(3, requirement.Count);

        var issue = await _store.SeedDefaultsAsync("ws", "issue-1");
        Assert.AreEqual(1, issue.Count);

        var task = await _store.SeedDefaultsAsync("ws", "task-1");
        Assert.AreEqual(3, task.Count);
        Assert.AreEqual("file_exists", task[0].CheckKind);

        // 幂等：已有条目原样返回，不重复生成。
        var again = await _store.SeedDefaultsAsync("ws", "defect-1");
        Assert.AreEqual(3, again.Count);
        CollectionAssert.AreEqual(
            defect.Select(i => i.ItemId).ToArray(),
            again.Select(i => i.ItemId).ToArray());
        Assert.AreEqual(3, (await _store.ListAsync("ws", "defect-1")).Count);
    }

    [TestMethod]
    public async Task SeedDefaults_MissingTask_ThrowsTaskNotFound()
    {
        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => _store.SeedDefaultsAsync("ws", "missing"));
        Assert.AreEqual(TaskChecklistRules.TaskNotFound, ex.Message);
    }

    [TestMethod]
    public async Task List_IsIsolatedByWorkspaceAndTask()
    {
        // workspace_tasks.task_id 为全局主键，跨工作区不能复用同一 task_id。
        await SeedTaskAsync("ws-a", "t1");
        await SeedTaskAsync("ws-a", "t2");
        await SeedTaskAsync("ws-b", "t3");
        await _store.CreateAsync("ws-a", "t1", "A-1");
        await _store.CreateAsync("ws-a", "t2", "A-2");
        await _store.CreateAsync("ws-b", "t3", "B-1");

        Assert.AreEqual("A-1", (await _store.ListAsync("ws-a", "t1")).Single().Title);
        Assert.AreEqual("A-2", (await _store.ListAsync("ws-a", "t2")).Single().Title);
        Assert.AreEqual("B-1", (await _store.ListAsync("ws-b", "t3")).Single().Title);
    }
}
