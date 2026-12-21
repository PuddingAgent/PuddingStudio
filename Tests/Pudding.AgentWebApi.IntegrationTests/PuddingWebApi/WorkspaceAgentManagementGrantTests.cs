using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PuddingCode.Configuration;
using PuddingCode.Tools;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Dtos;
using PuddingPlatform.Data.Entities;
using PuddingRuntime.Services.AgentTools;
using PuddingRuntime.Services.TaskTools;

namespace PuddingWebApiTests;

[TestClass, DoNotParallelize, TestCategory("Component.PuddingWebApi")]
public sealed class WorkspaceAgentManagementGrantTests
{
    private const string Url = "/api/workspaces/default/agents/leader/management-grant";

    private static async Task SeedAsync(IServiceProvider services, string id = "leader", bool taskBound = false)
    {
        var paths = services.GetRequiredService<PuddingDataPaths>();
        await AtomicFileWriter.WriteJsonAsync(paths.WorkspaceAgentRefFile("default", id),
            new WorkspaceAgentRef { WorkspaceId = "default", AgentInstanceId = id, IsEnabled = true }, JsonSerializerOptions.Web);
        await AtomicFileWriter.WriteJsonAsync(Path.Combine(paths.AgentInstanceRoot(id), "manifest.json"),
            new AgentInstanceManifest
            {
                WorkspaceId = "default", AgentInstanceId = id, DisplayName = id, PreferredModelId = "keep",
                Lifecycle = taskBound ? "TaskBound" : "Resident", BoundTaskId = taskBound ? "task" : null,
                Capabilities = new() { AllowedToolIds = ["cap-read"] }
            }, JsonSerializerOptions.Web);
    }

    [TestMethod]
    public async Task OnlyWorkspaceAdminCanToggleResidentGrant()
    {
        using var factory = new CustomWebApplicationFactory();
        factory.RegisterWorkspaceTestAdmin();
        using var client = factory.CreateClient();
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<PlatformDbContext>();
        var ws = await db.Workspaces.SingleAsync(x => x.WorkspaceId == "default");
        var member = new AppUserEntity { UserId = "member", Username = "member", Email = "member@example.test",
            UserType = UserType.SimpleUser, IsEnabled = true };
        db.AppUsers.Add(member);
        await db.SaveChangesAsync();
        db.WorkspaceMembers.Add(new() { WorkspaceEntityId = ws.Id, UserEntityId = member.Id, AccessLevel = WorkspaceAccessPolicy.Write });
        await db.SaveChangesAsync();
        await SeedAsync(services);
        var body = new { enabled = true };
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PutAsJsonAsync(Url, body)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", JwtHelper.GenerateToken("member", "member", "user"));
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(Url, body)).StatusCode);
        JwtHelper.SetBearerToken(client);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(Url, new { })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest,
            (await client.PutAsJsonAsync(Url, new { enabled = true, preferredModelId = "unexpected" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.PutAsJsonAsync(Url.Replace("leader", "missing"), body)).StatusCode);
        await SeedAsync(services, "admin");
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(Url.Replace("leader", "admin"), body)).StatusCode);
        await SeedAsync(services, taskBound: true);
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.PutAsJsonAsync(Url, body)).StatusCode);
        await SeedAsync(services);
        ws.IsEnabled = false;
        await db.SaveChangesAsync();
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.PutAsJsonAsync(Url, body)).StatusCode);
    }

    [TestMethod]
    public async Task HttpRevocationStopsBothToolsWithTheSameTurnAndEvidence()
    {
        using var factory = new CustomWebApplicationFactory();
        factory.RegisterWorkspaceTestAdmin();
        using var client = factory.CreateClient();
        JwtHelper.SetBearerToken(client);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await SeedAsync(services);
        var tasks = services.GetRequiredService<ManageTasksTool>();
        var agents = services.GetRequiredService<ManageAgentsTool>();
        var context = new ToolExecutionContext
        {
            WorkspaceId = "default", AgentInstanceId = "leader", SessionId = "main", PermissionEvidence = new("one", "allowed")
        };
        foreach (var enabled in new[] { true, false })
        {
            var response = await client.PutAsJsonAsync(Url, new { enabled });
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
            var agent = await response.Content.ReadFromJsonAsync<WorkspaceAgentDto>();
            Assert.AreEqual("keep", agent!.PreferredModelId);
            CollectionAssert.AreEquivalent(enabled ? new[] { "cap-read", "cap-manage-agents", "cap-manage-tasks" }
                : new[] { "cap-read" }, agent.SelectedCapabilityIds);
            foreach (var (tool, action) in new (IPuddingTool, string)[] { (tasks, "list"), (agents, "list_templates") })
            {
                var result = await tool.ExecuteAsync(new()
                {
                    ToolCallId = "one", ArgumentsJson = JsonSerializer.Serialize(new { action }), Context = context
                });
                Assert.AreEqual(enabled, result.Success, result.Error);
                if (!enabled)
                    Assert.AreEqual("Forbidden", JsonSerializer.Deserialize<JsonElement>(result.Error!).GetProperty("error").GetProperty("code").GetString());
            }
        }
    }
}
