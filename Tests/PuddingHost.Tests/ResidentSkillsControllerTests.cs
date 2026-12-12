using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PuddingCode.Configuration;
using PuddingHost.Controllers;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingRuntime.Services.Skills;

namespace PuddingHost.Tests;

public sealed class ResidentSkillsControllerTests
{
    private sealed class SkillDbFactory(DbContextOptions<PlatformDbContext> options) : IDbContextFactory<PlatformDbContext>
    {
        public PlatformDbContext CreateDbContext() => new(options);
    }

    [Fact]
    public async Task ResidentSkillsStayInsideTheWorkspaceAndReturnNoPathsOrBody()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var files = new AgentSkillFileService(PuddingDataPaths.FromRoot(dir.FullName));
            var factory = new SkillDbFactory(new DbContextOptionsBuilder<PlatformDbContext>()
                .UseSqlite($"Data Source={Path.Combine(dir.FullName, "test.db")};Pooling=false").Options);
            await using var db = factory.CreateDbContext();
            await db.Database.EnsureCreatedAsync();
            var workspace = new WorkspaceEntity { WorkspaceId = "ws", Slug = "ws", Name = "ws",
                Team = new TeamEntity { TeamId = "team", Name = "test" } };
            db.Workspaces.Add(workspace);
            await db.SaveChangesAsync();
            db.WorkspaceAgents.Add(new() { AgentId = "agent-1", Name = "test", WorkspaceEntityId = workspace.Id });
            await db.SaveChangesAsync();
            await files.CreateAsync("agent-1", new AgentSkillCreateRequest
            {
                SkillId = "note", Name = "笔记", Summary = "整理笔记", SkillMarkdown = "PRIVATE_BODY"
            });
            var controller = new ResidentSkillsController(factory, files);
            Assert.IsType<NotFoundResult>(await controller.List("wrong", "agent-1", default));
            Assert.IsType<NotFoundResult>(await controller.ChangeStar("wrong", "agent-1", "note", new(true), default));
            Assert.False((await files.GetIndexAsync("agent-1")).Skills.Single().Starred);
            Assert.IsType<OkObjectResult>(await controller.ChangeStar("ws", "agent-1", "note", new(true), default));
            Assert.True((await files.GetIndexAsync("agent-1")).Skills.Single().Starred);
            var list = Assert.IsType<OkObjectResult>(await controller.List("ws", "agent-1", default));
            var json = System.Text.Json.JsonSerializer.Serialize(list.Value);
            Assert.DoesNotContain("PRIVATE_BODY", json);
            Assert.DoesNotContain("PhysicalPath", json);
            Assert.IsType<OkObjectResult>(await controller.ChangeStar("ws", "agent-1", "note", new(false), default));
            Assert.False((await files.GetIndexAsync("agent-1")).Skills.Single().Starred);
        }
        finally { dir.Delete(true); }
    }
}
