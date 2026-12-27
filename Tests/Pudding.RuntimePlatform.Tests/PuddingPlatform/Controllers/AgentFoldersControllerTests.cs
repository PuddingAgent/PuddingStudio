using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;

namespace PuddingPlatformTests.Controllers;

[TestClass]
public sealed class AgentFoldersControllerTests
{
    [TestMethod]
    [DataRow("GET", WorkspaceAccessPolicy.None, false)]
    [DataRow("GET", WorkspaceAccessPolicy.ReadOnly, true)]
    [DataRow("POST", WorkspaceAccessPolicy.ReadOnly, false)]
    [DataRow("PUT", WorkspaceAccessPolicy.ReadOnly, false)]
    [DataRow("DELETE", WorkspaceAccessPolicy.ReadOnly, false)]
    [DataRow("PUT", WorkspaceAccessPolicy.Write, true)]
    public async Task DirectoryAndMembershipUseWorkspaceGrants(string method, WorkspaceAccessPolicy access, bool allowed)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        db.WorkspaceMembers.Add(new()
        {
            User = new() { UserId = "reader", Username = "reader", Email = "reader@example.invalid" },
            WorkspaceEntityId = 1,
            AccessLevel = access,
        });
        await db.SaveChangesAsync();
        using var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        var http = new DefaultHttpContext
        {
            RequestServices = services,
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "reader")], "test")),
        };
        http.Request.Method = method;
        var action = new ActionContext(http, new RouteData(), new ActionDescriptor());
        var api = new AgentFoldersController(null!);
        Assert.IsNotNull(api.GetType().GetCustomAttribute<AuthorizeAttribute>());
        var filter = api.GetType().GetCustomAttribute<WorkspaceEvidenceAccessAttribute>();
        Assert.IsNotNull(filter);
        var context = new ActionExecutingContext(action, [], new Dictionary<string, object?> { ["workspaceId"] = "default" }, api);
        var called = false;
        await filter.OnActionExecutionAsync(context, () =>
        {
            called = true;
            return Task.FromResult(new ActionExecutedContext(action, [], api));
        });
        Assert.AreEqual(allowed, called);
        if (!allowed) Assert.IsInstanceOfType<NotFoundResult>(context.Result);
    }
}
