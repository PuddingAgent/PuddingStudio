using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using PuddingAgent.Controllers;
using PuddingCode.Platform;
using Xunit;

namespace PuddingHost.Tests.Platform;

public sealed class PresetAvatarControllerTests
{
    [Fact]
    public void OnlyEnabledPackagedPngIsAvailableToAnonymousImageRequests()
    {
        var name = $"test-{Guid.NewGuid():N}.png";
        var directory = Path.Combine(AppContext.BaseDirectory, "wwwroot", "assets", "agent-avatars");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        var controller = new PresetAvatarController(new TestAvatarCatalog(name))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
        Assert.True(typeof(PresetAvatarController).GetMethod(nameof(PresetAvatarController.Image))!
            .IsDefined(typeof(AllowAnonymousAttribute), false));
        Assert.IsType<NotFoundResult>(controller.Image(name));
        try
        {
            File.WriteAllBytes(path, [137, 80, 78, 71]);
            var png = Assert.IsType<PhysicalFileResult>(controller.Image(name));
            Assert.Equal(path, png.FileName);
            Assert.Equal("image/png", png.ContentType);
            Assert.Equal("nosniff", controller.Response.Headers.XContentTypeOptions);
            Assert.IsType<NotFoundResult>(new PresetAvatarController(new TestAvatarCatalog(name, false)).Image(name));
            Assert.IsType<NotFoundResult>(new PresetAvatarController(new TestAvatarCatalog("other.png")).Image(name));
            foreach (var invalid in new[] { "../" + name, "..\\" + name, "file.txt", "file.png:stream.png" })
                Assert.IsType<NotFoundResult>(new PresetAvatarController(new TestAvatarCatalog(invalid)).Image(invalid));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private sealed class TestAvatarCatalog(string file, bool enabled = true) : IAgentAvatarCatalog
    {
        public IReadOnlyList<AgentAvatarDefinition> List() => [GetDefault()];
        public AgentAvatarDefinition GetDefault() => new("test", "test", file, "", null, null, 1, enabled);
        public AgentAvatarDefinition? Find(string avatarId) => null;
        public string? ResolveUrl(string? avatarId) => null;
    }
}
