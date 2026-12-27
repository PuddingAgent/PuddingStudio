using System.Net;
using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Data;
using PuddingPlatform.Middleware;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Mobile;

namespace PuddingPlatformTests.Security;

[TestClass, TestCategory("Component.PuddingPlatform")]
public sealed class MobileAuthLimitTests
{
    private sealed class Clock : TimeProvider
    {
        public long Seconds { get; set; }
        public override long GetTimestamp() => Seconds * TimestampFrequency;
    }

    private static DefaultHttpContext Request(MethodInfo method, string forwarded)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Request.Headers["X-Forwarded-For"] = forwarded;
        context.Request.Method = method.IsDefined(typeof(HttpGetAttribute)) ? "GET" : "POST";
        context.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(
            new ControllerActionDescriptor { ControllerTypeInfo = method.DeclaringType!.GetTypeInfo(), MethodInfo = method },
            method.GetCustomAttributes().OfType<IAllowAnonymous>().Single()), method.Name));
        return context;
    }

    [TestMethod]
    public async Task EveryAnonymousActionLimitsUntrustedPeersAndRecoversAfterWindow()
    {
        var actions = typeof(MobileAuthController).GetMethods().Where(m => m.IsDefined(typeof(AllowAnonymousAttribute))).ToArray();
        Assert.HasCount(7, actions);
        foreach (var action in actions)
        {
            var clock = new Clock();
            var nextCalls = 0;
            var limit = new MobileAuthRateLimitMiddleware(_ => { nextCalls++; return Task.CompletedTask; },
                new ConfigurationManager { ["Auth:TrustedProxy"] = "192.0.2.1" }, clock);
            var permits = action.Name == nameof(MobileAuthController.StartLogin) ? 5 :
                action.IsDefined(typeof(HttpGetAttribute)) ? 30 : 10;
            for (var i = 0; i < permits; i++)
                await limit.InvokeAsync(Request(action, $"203.0.113.{i}"));

            var blocked = Request(action, "198.51.100.1");
            clock.Seconds = 8;
            await limit.InvokeAsync(blocked);
            Assert.AreEqual(429, blocked.Response.StatusCode, action.Name);
            Assert.AreEqual("2", blocked.Response.Headers.RetryAfter.ToString());
            Assert.AreEqual(permits, nextCalls);
            clock.Seconds = 10;
            await limit.InvokeAsync(Request(action, "198.51.100.1"));
            Assert.AreEqual(permits + 1, nextCalls);
        }
    }

    [TestMethod]
    public async Task SeparateProxyClientsShareGlobalLimitAndKeepPollingBudget()
    {
        var limit = new MobileAuthRateLimitMiddleware(_ => Task.CompletedTask,
            new ConfigurationManager { ["Auth:TrustedProxy"] = "127.0.0.1" }, new Clock());
        var start = typeof(MobileAuthController).GetMethod(nameof(MobileAuthController.StartLogin))!;
        for (var i = 1; i <= 41; i++)
        {
            var request = Request(start, $"203.0.113.{i}");
            await limit.InvokeAsync(request);
            Assert.AreEqual(i <= 40 ? 200 : 429, request.Response.StatusCode);
        }
        var poll = Request(typeof(MobileAuthController).GetMethod(nameof(MobileAuthController.LoginStatus))!, "203.0.113.1");
        await limit.InvokeAsync(poll);
        Assert.AreEqual(200, poll.Response.StatusCode);
    }

    private static MobileAuthController Controller(PlatformDbContext db, string proxy = "127.0.0.1")
    {
        var config = new ConfigurationManager { ["Auth:TrustedProxy"] = proxy };
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Request.Headers["X-Forwarded-For"] = "203.0.113.5";
        context.Request.Headers.UserAgent = new string('a', 2048);
        return new MobileAuthController(db, config, new Sm2JwtSigner(config, NullLogger<Sm2JwtSigner>.Instance), new())
        {
            ControllerContext = new ControllerContext { HttpContext = context }
        };
    }

    private static async Task<PlatformDbContext> Database()
    {
        var db = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await MobileSchema.EnsureAsync(db);
        return db;
    }

    [TestMethod]
    public async Task StartLoginLimitsPendingByResolvedIpAndBoundsStoredMetadata()
    {
        await using var db = await Database();
        var controller = Controller(db);
        for (var i = 0; i < MobileAuthController.MaxPendingPerIp; i++)
            Assert.IsInstanceOfType<OkObjectResult>(await controller.StartLogin(default));

        var blocked = Controller(db);
        var result = await blocked.StartLogin(default);
        Assert.AreEqual(429, ((StatusCodeResult)result).StatusCode);
        Assert.IsFalse(blocked.Response.Headers.ContainsKey("Set-Cookie"));
        Assert.AreEqual(MobileAuthController.MaxPendingPerIp, await db.Database.SqlQuery<int>($"""
            SELECT COUNT(*) AS Value FROM mobile_qr_logins WHERE client_ip='203.0.113.5' AND length(user_agent)=512
            """).SingleAsync());

        var direct = Controller(db, "192.0.2.2");
        Assert.IsInstanceOfType<OkObjectResult>(await direct.StartLogin(default));
        Assert.AreEqual(1, await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS Value FROM mobile_qr_logins WHERE client_ip='127.0.0.1'").SingleAsync());
        await db.Database.ExecuteSqlAsync($"UPDATE mobile_qr_logins SET status='rejected'");
        Assert.IsInstanceOfType<OkObjectResult>(await blocked.StartLogin(default));
    }

    [TestMethod]
    public async Task ConcurrentRequestsCannotReserveTheLastSlotTwice()
    {
        var options = new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlite($"Data Source=qr-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False").Options;
        await using var db = new PlatformDbContext(options);
        await db.Database.OpenConnectionAsync();
        await MobileSchema.EnsureAsync(db);
        var controller = Controller(db);
        for (var i = 1; i < MobileAuthController.MaxPendingPerIp; i++)
            Assert.IsInstanceOfType<OkObjectResult>(await controller.StartLogin(default));

        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<IActionResult> Reserve()
        {
            await using var connection = new PlatformDbContext(options);
            var request = Controller(connection);
            await start.Task;
            return await request.StartLogin(default);
        }
        var contenders = new[] { Reserve(), Reserve() };
        start.SetResult();
        var results = await Task.WhenAll(contenders);
        Assert.HasCount(1, results.OfType<OkObjectResult>().ToList());
        Assert.AreEqual(429, results.OfType<StatusCodeResult>().Single().StatusCode);
        Assert.AreEqual(MobileAuthController.MaxPendingPerIp,
            await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS Value FROM mobile_qr_logins").SingleAsync());
    }

    [TestMethod]
    public async Task GlobalQuotaIgnoresExpiredRowsAndOnlyBackgroundCleanupDeletesOldRows()
    {
        await using var db = await Database();
        var now = DateTimeOffset.UtcNow;
        await db.Database.ExecuteSqlAsync($"""
            WITH RECURSIVE nums(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM nums WHERE n<{MobileAuthController.MaxPendingGlobal})
            INSERT INTO mobile_qr_logins(login_id,challenge,status,client_ip,poll_token_hash,expires_at_utc,created_at_utc)
            SELECT n,'challenge','pending','peer-'||n,'hash',{now.AddMinutes(1)},{now} FROM nums
            """);
        var controller = Controller(db);
        Assert.AreEqual(429, ((StatusCodeResult)await controller.StartLogin(default)).StatusCode);
        await db.Database.ExecuteSqlAsync($"UPDATE mobile_qr_logins SET expires_at_utc={now.AddHours(-2)} WHERE login_id='1'");
        await db.Database.ExecuteSqlAsync($"UPDATE mobile_qr_logins SET expires_at_utc={now.AddMinutes(-1)} WHERE login_id='2'");
        Assert.IsInstanceOfType<OkObjectResult>(await controller.StartLogin(default));
        Assert.IsInstanceOfType<OkObjectResult>(await controller.StartLogin(default));
        Assert.AreEqual(1, await MobileQrLoginCleanup.PruneAsync(db, now, default));
        Assert.AreEqual(0, await MobileQrLoginCleanup.PruneAsync(db, now, default));
        Assert.AreEqual(MobileAuthController.MaxPendingGlobal + 1,
            await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS Value FROM mobile_qr_logins").SingleAsync());
    }

    [TestMethod]
    public async Task BothPollsRejectWrongSecretsAndAcceptMatchingHashes()
    {
        await using var db = await Database();
        var now = DateTimeOffset.UtcNow;
        var hash = DeviceProof.Hash("valid");
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO mobile_device_enrollments(enrollment_id,user_id,challenge,status,poll_token_hash,expires_at_utc,created_at_utc,updated_at_utc)
            VALUES('id','user','challenge','claimed',{hash},{now.AddMinutes(1)},{now},{now});
            INSERT INTO mobile_qr_logins(login_id,challenge,status,poll_token_hash,expires_at_utc,created_at_utc)
            VALUES('id','challenge','pending',{hash},{now.AddMinutes(1)},{now})
            """);
        var controller = Controller(db);
        Assert.IsInstanceOfType<UnauthorizedResult>(await controller.Status("id", "wrong", default));
        Assert.IsInstanceOfType<OkObjectResult>(await controller.Status("id", "valid", default));
        controller.Request.Headers.Cookie = "qr-id=wrong";
        Assert.IsInstanceOfType<UnauthorizedResult>(await controller.LoginStatus("id", default));
        controller.Request.Headers.Cookie = "qr-id=valid";
        Assert.IsInstanceOfType<OkObjectResult>(await controller.LoginStatus("id", default));
    }
}
