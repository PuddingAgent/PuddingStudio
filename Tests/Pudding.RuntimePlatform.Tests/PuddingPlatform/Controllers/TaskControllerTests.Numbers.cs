using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Tasks;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Services.Tasks;

namespace PuddingPlatformTests.Controllers;

public sealed partial class TaskControllerTests
{
    [TestMethod]
    public async Task ConcurrentCreates_AllocatePerWorkspaceAndParent_WithoutConsumingRootNumbers()
    {
        var root = await CreateTaskAsync("root");
        var other = await _store.CreateTaskAsync(new() { WorkspaceId = "other", Title = "other" });
        Assert.AreEqual("#1", other.DisplayKey);
        var tasks = await Task.WhenAll(Enumerable.Range(0, 12).Select(i => Task.Run(() =>
            _store.CreateWithParentAsync(new() { WorkspaceId = WorkspaceId, Title = $"card-{i}" },
                i % 2 == 0 ? root.TaskId : null, default))));
        CollectionAssert.AreEquivalent(new[] { "#2", "#3", "#4", "#5", "#6", "#7",
            "#1_01", "#1_02", "#1_03", "#1_04", "#1_05", "#1_06" }, tasks.Select(t => t.DisplayKey).ToArray());

        await using var db = await _dbFactory.CreateDbContextAsync();
        await db.Database.ExecuteSqlRawAsync("""
            UPDATE workspace_tasks SET subtask_number = 99, display_key = '#1_99'
            WHERE workspace_id = 'ws-1' AND display_key = '#1_06'
            """);
        var child = await _store.CreateWithParentAsync(new() { WorkspaceId = WorkspaceId, Title = "100" }, root.TaskId, default);
        Assert.AreEqual("#1_100", child.DisplayKey);
    }

    [TestMethod]
    public async Task ListAndCatalog_FilterByNumberTitleAndId_BeforeCountsAndPaging()
    {
        await using var db = await _dbFactory.CreateDbContextAsync();
        var seed = Card("seed");
        seed.DisplayKey = "#255";
        seed.TaskNumber = 255;
        db.WorkspaceTasks.Add(seed);
        await db.SaveChangesAsync();
        var parent = await CreateTaskAsync("parent");
        var child = await _store.CreateWithParentAsync(new()
        {
            WorkspaceId = WorkspaceId, Title = "Fix Export", WorkItemKind = WorkItemKind.Defect,
            DefectSeverity = DefectSeverity.Critical,
        }, parent.TaskId, default);
        var api = CreateController();
        foreach (var term in new[] { "#256_01", "256_01", "export", child.TaskId, "#256 Fix" })
        {
            var list = AssertPage(await api.List(WorkspaceId, null, null, null, null, q: term));
            var catalog = await CatalogAsync(q: term);
            Assert.AreEqual(1, list.TotalCount);
            Assert.AreEqual(1, catalog.Counts.All);
            Assert.AreEqual("#256_01", list.Items.Single().DisplayKey);
            Assert.AreEqual("critical", catalog.Items.Single().DefectSeverity);
        }
        foreach (var term in new[] { "#256", "256" })
        {
            var page = AssertPage(await api.List(WorkspaceId, null, null, null, null, limit: 1, q: term));
            Assert.AreEqual(2, page.TotalCount);
            Assert.AreEqual("#256", page.Items.Single().DisplayKey);
            Assert.AreEqual(2, (await CatalogAsync(q: term)).Counts.All);
        }
        var filtered = AssertPage(await api.List(WorkspaceId, null, null, null, null, q: "#256", defectSeverity: "critical"));
        Assert.AreEqual(1, filtered.TotalCount);
        Assert.AreEqual(child.TaskId, filtered.Items.Single().TaskId);
        var result = await api.Catalog(WorkspaceId, q: "#256", defectSeverity: "critical");
        var catalogPage = Assert.IsInstanceOfType<TaskCatalogPageDto>(Assert.IsInstanceOfType<OkObjectResult>(result.Result).Value);
        Assert.AreEqual(1, catalogPage.Counts.All);
        Assert.AreEqual(child.TaskId, catalogPage.Items.Single().TaskId);
        Assert.IsEmpty(AssertPage(await api.List(WorkspaceId, null, null, null, null, defectSeverity: "minor")).Items);
    }

    [TestMethod]
    public async Task ListAndCatalog_KeysetPages_UseTheSameOrderInBothDirections()
    {
        var api = CreateController();
        var first = await CreateTaskAsync("first");
        var second = await CreateTaskAsync("second");
        var child = await _store.CreateWithParentAsync(new() { WorkspaceId = WorkspaceId, Title = "A" }, second.TaskId, default);
        var next = await _store.CreateWithParentAsync(new() { WorkspaceId = WorkspaceId, Title = "B" }, second.TaskId, default);
        var instant = DateTimeOffset.UtcNow;
        await using var db = await _dbFactory.CreateDbContextAsync();
        foreach (var row in await db.WorkspaceTasks.ToArrayAsync())
        {
            row.Priority = row.TaskId == first.TaskId ? TaskPriority.P0 : TaskPriority.P2;
            row.CreatedAtUtc = row.TaskId == child.TaskId ? instant.AddDays(-1) : instant;
            row.UpdatedAtUtc = row.TaskId == next.TaskId ? instant.AddTicks(1) : instant;
        }
        await db.SaveChangesAsync();
        var all = await db.WorkspaceTasks.AsNoTracking().ToListAsync();
        foreach (var field in new string?[] { null, "number", "priority", "createdAt", "updatedAt" })
        foreach (var dir in new string?[] { null, "asc" })
        {
            var expected = field switch
            {
                null or "number" => dir == "asc" ? new[] { "#1", "#2", "#2_01", "#2_02" } : ["#2", "#2_01", "#2_02", "#1"],
                _ => all.OrderBy(t => (dir == "asc" ? 1L : -1L) * (field switch
                    {
                        "priority" => (long)t.Priority, "createdAt" => t.CreatedAtUtc.UtcTicks, _ => t.UpdatedAtUtc.UtcTicks
                    })).ThenBy(t => t.TaskId, StringComparer.Ordinal).Select(t => t.DisplayKey).ToArray()
            };
            string? cursor = null;
            foreach (var key in expected)
            {
                var list = AssertPage(await api.List(WorkspaceId, null, null, null, null,
                    limit: 1, cursor: cursor, sortBy: field, sortDir: dir));
                var result = await api.Catalog(WorkspaceId, limit: 1, cursor: cursor, sortBy: field, sortDir: dir);
                var catalog = Assert.IsInstanceOfType<TaskCatalogPageDto>(Assert.IsInstanceOfType<OkObjectResult>(result.Result).Value);
                Assert.AreEqual(key, list.Items.Single().DisplayKey, $"{field}/{dir}");
                Assert.AreEqual(key, catalog.Items.Single().DisplayKey, $"{field}/{dir}");
                Assert.AreEqual(4, list.TotalCount);
                Assert.AreEqual(4, catalog.Counts.All);
                Assert.AreEqual(list.NextCursor, catalog.NextCursor);
                cursor = list.NextCursor;
            }
            Assert.IsNull(cursor);
        }
    }

    [TestMethod]
    public async Task DependencyListAndDag_ResolveBothKeysAfterParentChanges()
    {
        var first = await CreateTaskAsync("before");
        var second = await CreateTaskAsync("after");
        var parent = await CreateTaskAsync("root");
        var deps = new TaskDependencyStore(_dbFactory, TimeProvider.System);
        var edge = await deps.AddAsync(WorkspaceId, first.TaskId, second.TaskId);
        Assert.AreEqual("#1", edge.PredecessorDisplayKey);
        Assert.AreEqual("#2", edge.SuccessorDisplayKey);
        var api = CreateController();
        var attached = AssertOkDto(await api.SetParent(WorkspaceId, first.TaskId, new(first.Version, parent.TaskId), default));
        Assert.AreEqual("#3_01", attached.DisplayKey);
        var detail = AssertOkDto(await api.Get(WorkspaceId, first.TaskId, default));
        Assert.AreEqual("#3_01", detail.DisplayKey);
        var updated = (await deps.ListAsync(WorkspaceId, second.TaskId)).Single();
        Assert.AreEqual(attached.DisplayKey, updated.PredecessorDisplayKey);
        var dag = Assert.IsInstanceOfType<TaskDagResponseDto>(Assert.IsInstanceOfType<OkObjectResult>((await api.Dag(WorkspaceId)).Result).Value);
        Assert.AreEqual("#3_01", dag.Nodes.Single(n => n.TaskId == first.TaskId).DisplayKey);
        Assert.AreEqual("#3_01", dag.Edges.Single().PredecessorDisplayKey);
        Assert.AreEqual("#2", dag.Edges.Single().SuccessorDisplayKey);
        var admin = new WorkspaceTaskAdminService(_dbFactory);
        Assert.AreEqual("#3_01", (await admin.GetTaskAsync(WorkspaceId, second.TaskId))!.Dependencies!.Predecessors.Single().DisplayKey);
        Assert.AreEqual("#2", (await admin.GetTaskAsync(WorkspaceId, first.TaskId))!.Dependencies!.Successors.Single().DisplayKey);
    }
}
