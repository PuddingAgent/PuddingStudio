using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json;
using PuddingCode.Configuration;
using PuddingHost.Controllers;
using PuddingPlatform.Services;
using PuddingRuntime.Services.Skills;

namespace PuddingHost.Tests;

public sealed class ResidentSkillsControllerTests
{
    [Fact]
    public async Task ResidentSkillsStayInsideTheWorkspaceAndReturnNoPathsOrBody()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var paths = PuddingDataPaths.FromRoot(dir.FullName);
            var files = new AgentSkillFileService(paths);
            var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            var root = paths.AgentInstanceRoot("agent-1");
            Directory.CreateDirectory(root);
            await File.WriteAllTextAsync(Path.Combine(root, "manifest.json"), JsonSerializer.Serialize(
                new AgentInstanceManifest { AgentInstanceId = "agent-1", WorkspaceId = "ws", TemplateId = "test" }, json));
            // A stale reference in another workspace must not grant access to this instance.
            foreach (var workspace in new[] { "ws", "wrong" })
            {
                var reference = paths.WorkspaceAgentRefFile(workspace, "agent-1");
                var folder = Path.GetDirectoryName(reference)!;
                Directory.CreateDirectory(folder);
                await File.WriteAllTextAsync(reference, JsonSerializer.Serialize(new WorkspaceAgentRef
                {
                    WorkspaceId = workspace, AgentInstanceId = "agent-1", IsEnabled = true,
                    AgentPath = Path.GetRelativePath(folder, root)
                }, json));
            }
            using var services = new ServiceCollection().BuildServiceProvider();
            var agents = new WorkspaceAgentFileService(paths, null!, null!,
                services.GetRequiredService<IServiceScopeFactory>(), NullLogger<WorkspaceAgentFileService>.Instance);
            await files.CreateAsync("agent-1", new AgentSkillCreateRequest
            {
                SkillId = "note", Name = "笔记", Summary = "整理笔记", SkillMarkdown = "PRIVATE_BODY"
            });
            var controller = new ResidentSkillsController(agents, new PuddingAgent.Services.ResidentSkillFiles(files));
            Assert.IsType<NotFoundResult>(await controller.List("missing", "agent-1", default));
            Assert.IsType<NotFoundResult>(await controller.List("..", "agent-1", default));
            Assert.IsType<NotFoundResult>(await controller.List("wrong", "agent-1", default));
            Assert.IsType<NotFoundResult>(await controller.ChangeStar("wrong", "agent-1", "note", new(true), default));
            Assert.False((await files.GetIndexAsync("agent-1")).Skills.Single().Starred);
            Assert.IsType<OkObjectResult>(await controller.ChangeStar("ws", "agent-1", "note", new(true), default));
            Assert.True((await files.GetIndexAsync("agent-1")).Skills.Single().Starred);
            var list = Assert.IsType<OkObjectResult>(await controller.List("ws", "agent-1", default));
            var payload = JsonSerializer.Serialize(list.Value);
            Assert.DoesNotContain("PRIVATE_BODY", payload);
            Assert.DoesNotContain("PhysicalPath", payload);
            Assert.IsType<OkObjectResult>(await controller.ChangeStar("ws", "agent-1", "note", new(false), default));
            Assert.False((await files.GetIndexAsync("agent-1")).Skills.Single().Starred);
        }
        finally { dir.Delete(true); }
    }
}
