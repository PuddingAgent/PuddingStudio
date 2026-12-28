using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PuddingAuthentication;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Services;
using PuddingPlatform.Utils;

namespace PuddingPlatformTests.Security;

[TestClass, TestCategory("Component.PuddingPlatform")]
public sealed class AccountSecurityTests
{
    private static readonly NullLogger<AuthApiController> Log = NullLogger<AuthApiController>.Instance;
    private static JsonElement Ok(IActionResult result)
    {
        Assert.IsInstanceOfType<OkObjectResult>(result);
        return JsonSerializer.SerializeToElement(((OkObjectResult)result).Value, JsonSerializerOptions.Web);
    }

    private sealed class AccountTestClock : TimeProvider
    {
        public long Seconds = 1800000000;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeSeconds(Seconds);
    }

    [TestMethod]
    public async Task PasswordMfaRecoveryAndChangePasswordPersistInSqlite()
    {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<PuddingPlatform.Data.PlatformDbContext>()
            .UseSqlite(connection).Options;
        await using var db = new PuddingPlatform.Data.PlatformDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var repo = new AppUserRepository(db);
        const string password = "Ac7!Current";
        const string next = "F8!NewPassword";
        await repo.CreateAsync("alice", "Alice", "alice@example.org", PasswordHasher.Hash(password), "admin", "Alice");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jwt:Key"] = Guid.NewGuid().ToString("N")
        }).Build();
        var clock = new AccountTestClock();
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var services = new ServiceCollection();
            services.AddSingleton<TimeProvider>(clock);
            services.AddAccountSecurity(config, dir.FullName);
            using var provider = services.BuildServiceProvider();
            var passkeys = provider.GetRequiredService<PasskeyService>();
            var session = new Mock<ISession>();
            var context = new DefaultHttpContext
            {
                Session = session.Object,
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "alice")], "Bearer"))
            };
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            var controller = new AuthApiController(config, repo, new Sm2JwtSigner(config, NullLogger<Sm2JwtSigner>.Instance),
                provider.GetRequiredService<UserMfaStore>(), provider.GetRequiredService<MfaChallengeStore<PasswordChallenge>>(),
                provider.GetRequiredService<LoginBruteForceGuard>()) { ControllerContext = new() { HttpContext = context } };
            Task<IActionResult> Login(string pass = password) => controller.Login(new("alice", pass), Log, default);
            Task<IActionResult> Verify(string id, string code, bool recovery = false) =>
                controller.VerifyMfa(new(id, code, recovery), Log, default);
            context.Request.Host = new HostString("localhost", 8201);
            context.Request.Scheme = "http";
            context.Request.Headers.Origin = "http://localhost:8201";
            var start = Ok(await controller.RegisterPasskeyOptions(new(password, "Laptop"), passkeys, default));
            Assert.IsTrue(start.TryGetProperty("challengeId", out _));
            Assert.IsInstanceOfType<BadRequestObjectResult>(await controller.DeletePasskey(
                "dummy", new("wrong"), default));
            context.Request.Headers.Origin = "https://other.example.org";
            Assert.IsInstanceOfType<BadRequestObjectResult>(controller.PasskeyOptions(passkeys));
            var setup = Ok(await controller.SetupTotp(new(password), default));
            var secret = TotpAlgorithm.DecodeBase32(setup.GetProperty("manualKey").GetString()!);
            string Code() => TotpAlgorithm.ComputeCode(secret, clock.Seconds / 30);
            var priorVersion = (await repo.FindByIdAsync("alice"))!.TokenVersion;
            var codes = Ok(await controller.ConfirmTotp(new(Code()), default)).GetProperty("recoveryCodes");
            Assert.AreNotEqual(priorVersion, (await repo.FindByIdAsync("alice"))!.TokenVersion);
            Assert.AreEqual(8, codes.GetArrayLength());
            var summary = Ok(await controller.Security(default));
            Assert.IsTrue(summary.GetProperty("totpEnabled").GetBoolean());
            Assert.IsFalse(summary.ToString().Contains("secret", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(codes[0].GetString()!, summary.ToString());
            var first = Ok(await Login());
            Assert.AreEqual("mfa_required", first.GetProperty("status").GetString());
            Assert.IsFalse(first.TryGetProperty("token", out _));
            session.Verify(s => s.Set(It.IsAny<string>(), It.IsAny<byte[]>()), Times.Never);
            string Id(JsonElement response) => response.GetProperty("challengeId").GetString()!;
            var id = Id(first);
            Assert.IsInstanceOfType<BadRequestObjectResult>(await Verify(id, Code()));
            clock.Seconds += 30;
            context.Connection.RemoteIpAddress = IPAddress.IPv6None;
            Assert.IsInstanceOfType<BadRequestObjectResult>(await Verify(id, Code()));
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            Assert.IsTrue(Ok(await Verify(id, Code())).TryGetProperty("token", out _));
            Assert.IsInstanceOfType<BadRequestObjectResult>(await Verify(id, codes[0].GetString()!, true));
            Assert.IsTrue(Ok(await Verify(Id(Ok(await Login())), codes[0].GetString()!, true)).TryGetProperty("token", out _));
            Assert.IsInstanceOfType<BadRequestObjectResult>(await Verify(Id(Ok(await Login())), codes[0].GetString()!, true));
            Assert.AreEqual(7, Ok(await controller.Security(default)).GetProperty("recoveryCodesRemaining").GetInt32());

            id = Id(Ok(await Login()));
            Ok(await controller.ChangeOwnPassword(new(password, next), Log, default));
            db.ChangeTracker.Clear();
            Assert.AreEqual("error", Ok(await Login()).GetProperty("status").GetString());
            Assert.IsInstanceOfType<BadRequestObjectResult>(await Verify(id, codes[1].GetString()!, true));
            clock.Seconds += 601;
            id = Id(Ok(await Login(next)));
            for (var i = 1; i <= 5; i++)
            {
                var response = (ObjectResult)await Verify(id, "wrong");
                Assert.AreEqual(i == 5 ? 429 : 400, response.StatusCode);
            }
            Assert.AreEqual(429, ((ObjectResult)await Login(next)).StatusCode);
            clock.Seconds += 601;
            Assert.IsInstanceOfType<BadRequestObjectResult>(await controller.DisableTotp(new(password, Code()), default));
            Ok(await controller.DisableTotp(new(next, Code()), default));
            Assert.IsTrue(Ok(await Login(next)).TryGetProperty("token", out _));
        }
        finally { dir.Delete(true); }
    }
}
