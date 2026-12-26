using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PuddingMcpHub;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatformTests.Controllers.Api;

[TestClass]
[TestCategory("Component.PuddingPlatform")]
public sealed class LocalMcpServerSettingsControllerTests
{
    [TestMethod]
    public async Task WorkspaceManageReadsButOnlyAdminChangesGlobalPort()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        await using var db = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var workspace = await db.Workspaces.SingleAsync(w => w.WorkspaceId == "default");
        var user = new AppUserEntity { UserId = "mcp-manager", UserType = UserType.SimpleUser, Email = "mcp@example.test" };
        db.WorkspaceMembers.Add(new() { User = user, Workspace = workspace, AccessLevel = WorkspaceAccessPolicy.Manage });
        await db.SaveChangesAsync();

        var settings = new WorkspaceManagerHubSettings();
        var context = new DefaultHttpContext { User = new(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, user.UserId)], "test")) };
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        var controller = new LocalMcpServerSettingsController(db, settings)
            { ControllerContext = new() { HttpContext = context } };
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var request = new LocalMcpServerSettingsController.EndpointRequest(((IPEndPoint)listener.LocalEndpoint).Port);
        Assert.IsInstanceOfType<OkObjectResult>(await controller.Get("default", default));
        var denied = Assert.IsInstanceOfType<ObjectResult>(await controller.Put("default", request, default));
        Assert.AreEqual(StatusCodes.Status403Forbidden, denied.StatusCode);
        Assert.AreEqual(0, settings.Read().Port);

        user.UserType = UserType.Admin;
        await db.SaveChangesAsync();
        Assert.IsInstanceOfType<OkObjectResult>(await controller.Put("default", request, default));
        Assert.AreEqual(request.Port, settings.Read().Port);
        settings.Enabled = false;
        var disabled = Assert.IsInstanceOfType<ObjectResult>(await controller.Put("default", request, default));
        Assert.AreEqual(StatusCodes.Status409Conflict, disabled.StatusCode);
        workspace.IsFrozen = true;
        await db.SaveChangesAsync();
        Assert.IsInstanceOfType<ForbidResult>(await controller.Put("default", request, default));
    }

    private sealed class WorkspaceManagerHubSettings : ILocalHubSettings
    {
        private int port;
        public bool Enabled { get; set; } = true;
        public LocalHubEndpointSettings Read() => new(port, 0, null, false, null, false) { Enabled = Enabled };

        public Task<LocalHubEndpointSettings> UpdateEndpointAsync(int value, string? bindAddress, CancellationToken ct)
        {
            if (!Enabled) throw new InvalidOperationException("已禁用");
            port = value;
            return Task.FromResult(Read());
        }
    }
}
