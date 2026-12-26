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
