using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using PuddingPlatform.Data;
using PuddingPlatform.Services.Tasks;

namespace PuddingWebApiTests;

[TestClass, DoNotParallelize, TestCategory("Component.PuddingWebApi")]
public sealed class TaskControllerMobileBatchTests
{
    [TestMethod]
    public async Task BoardBatchHonorsClientVersionsAndReturnsResultsInOrder()
    {
        using var factory = new CustomWebApplicationFactory();
        factory.UseLoopbackHttp();
        using var client = factory.CreateClient();
        JwtHelper.SetBearerToken(client);
        factory.RegisterWorkspaceTestAdmin();
        await using var scope = factory.Services.CreateAsyncScope();
        await WorkspaceTaskSchemaBootstrapper.EnsureCreatedAsync(scope.ServiceProvider.GetRequiredService<PlatformDbContext>());
        const string tasks = "/api/workspaces/default/tasks";
        var versions = new Dictionary<string, int>();
        for (var i = 0; i < 32; i++)
        {
            using var created = await client.PostAsJsonAsync(tasks, new { title = $"board {i}" });
            created.EnsureSuccessStatusCode();
            var card = await created.Content.ReadFromJsonAsync<JsonElement>();
            versions.Add(card.GetProperty("taskId").GetString()!, card.GetProperty("version").GetInt32());
        }
        var ids = versions.Keys.ToArray();
        using var edit = await client.PatchAsJsonAsync(tasks + "/" + ids[0],
            new { title = "changed elsewhere", expectedVersion = versions[ids[0]] });
        edit.EnsureSuccessStatusCode();
        using var batch = await client.PostAsJsonAsync(tasks + "/batch",
            new { taskIds = ids, expectedVersions = versions, status = "Ready" });
        batch.EnsureSuccessStatusCode();
        var result = await batch.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual(31, result.GetProperty("succeededCount").GetInt32());
        var items = result.GetProperty("items");
        Assert.AreEqual("task.version_conflict", items[0].GetProperty("code").GetString());
        CollectionAssert.AreEqual(ids, items.EnumerateArray().Select(i => i.GetProperty("taskId").GetString()).ToArray());
        var stale = await client.GetFromJsonAsync<JsonElement>(tasks + "/" + ids[0]);
        Assert.AreEqual("Backlog", stale.GetProperty("status").GetString());
        Assert.AreEqual("changed elsewhere", stale.GetProperty("title").GetString());
    }

    [TestMethod]
    public async Task StatusAloneChangesReadyWithoutPatchFallback()
    {
        using var factory = new CustomWebApplicationFactory();
        factory.UseLoopbackHttp();
        using var client = factory.CreateClient();
        JwtHelper.SetBearerToken(client);
        factory.RegisterWorkspaceTestAdmin();
        await using var scope = factory.Services.CreateAsyncScope();
        await WorkspaceTaskSchemaBootstrapper.EnsureCreatedAsync(scope.ServiceProvider.GetRequiredService<PlatformDbContext>());
        const string tasks = "/api/workspaces/default/tasks";
        using var created = await client.PostAsJsonAsync(tasks, new { title = "移动端状态" });
        created.EnsureSuccessStatusCode();
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("taskId").GetString();
        using var batch = await client.PostAsJsonAsync(tasks + "/batch", new { taskIds = new[] { id }, status = "Ready" });
        batch.EnsureSuccessStatusCode();
        Assert.AreEqual(1, (await batch.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("succeededCount").GetInt32());
        Assert.AreEqual("Ready", (await client.GetFromJsonAsync<JsonElement>(tasks + "/" + id)).GetProperty("status").GetString());
    }
}
