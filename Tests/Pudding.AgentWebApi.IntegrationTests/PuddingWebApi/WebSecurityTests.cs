using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.HttpLogging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;

namespace PuddingWebApiTests;

[TestClass]
[TestCategory("Component.PuddingWebApi")]
[DoNotParallelize]
public sealed class WebSecurityTests
{
    [TestMethod]
    public async Task Avatar_RequiresAuthenticationBeforeLookingUpAnyAccount()
    {
        using var factory = new CustomWebApplicationFactory();
        factory.RegisterWorkspaceTestAdmin();
        using var client = factory.CreateClient();
        const string known = "/api/users/admin/avatar";
        const string unknown = "/api/users/missing/avatar";
        using var first = await client.GetAsync(known);
        using var second = await client.GetAsync(unknown);
        Assert.AreEqual(HttpStatusCode.Unauthorized, first.StatusCode);
        Assert.AreEqual(first.StatusCode, second.StatusCode);
        Assert.AreEqual(await first.Content.ReadAsStringAsync(), await second.Content.ReadAsStringAsync());

        JwtHelper.SetBearerToken(client);
        Assert.AreEqual(HttpStatusCode.OK, (await client.GetAsync(known)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.GetAsync(unknown)).StatusCode);
    }

    [TestMethod]
    public async Task StreamMetrics_RequiresPlatformAdmin()
    {
        using var factory = new CustomWebApplicationFactory();
        factory.RegisterWorkspaceTestAdmin();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        db.AppUsers.Add(new AppUserEntity
        {
            UserId = "reader", Username = "reader", Email = "reader@example.test",
            UserType = UserType.SimpleUser, TokenVersion = JwtHelper.TestVersion,
        });
        await db.SaveChangesAsync();

        const string path = "/api/sessions/metrics";
        using var client = factory.CreateClient();
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync(path)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            JwtHelper.GenerateToken("reader", "reader", "user"));
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.GetAsync(path)).StatusCode);
        JwtHelper.SetBearerToken(client);
        Assert.AreEqual(HttpStatusCode.OK, (await client.GetAsync(path)).StatusCode);
    }

    [TestMethod]
    public async Task Headers_CoverErrorsAndSuccess_HstsOnlyOnHttpsOutsideDevelopment()
    {
        using var factory = new CustomWebApplicationFactory { EnvironmentName = "Production" };
        using var client = factory.CreateClient();
        using var error = await client.GetAsync("http://localhost/api/users/missing/avatar");
        Assert.AreEqual(HttpStatusCode.Unauthorized, error.StatusCode);
        Assert.IsFalse(error.Headers.Contains("Strict-Transport-Security"));
        using var ok = await client.GetAsync("https://localhost/api/system/build-identity");
        Assert.AreEqual(HttpStatusCode.OK, ok.StatusCode);
        Assert.AreEqual("max-age=31536000", ok.Headers.GetValues("Strict-Transport-Security").Single());
        foreach (var response in new[] { error, ok })
        {
            var csp = response.Headers.GetValues("Content-Security-Policy").Single();
            StringAssert.Contains(csp, "script-src 'self';");
            StringAssert.Contains(csp, "object-src 'none'");
            StringAssert.Contains(csp, "frame-ancestors 'self'");
            var permissions = response.Headers.GetValues("Permissions-Policy").Single();
            StringAssert.Contains(permissions, "camera=(self)");
            StringAssert.Contains(permissions, "microphone=(self)");
            StringAssert.Contains(permissions, "geolocation=()");
        }
    }

    [TestMethod]
    public void HttpLogs_RetainPathMethodStatusAndDurationWithoutQuery()
    {
        using var factory = new CustomWebApplicationFactory();
        var fields = factory.Services.GetRequiredService<IOptions<HttpLoggingOptions>>().Value.LoggingFields;
        Assert.AreEqual(HttpLoggingFields.RequestMethod | HttpLoggingFields.RequestPath |
            HttpLoggingFields.ResponseStatusCode | HttpLoggingFields.Duration, fields);
    }

    [TestMethod]
    [DataRow("Production", "http://localhost:8000", false)]
    [DataRow("Development", "http://localhost:8000", true)]
    [DataRow("Development", "http://localhost:8080", false)]
    public async Task Cors_DefaultsToSameOriginExceptForDevServer(string environment, string origin, bool allowed)
    {
        using var factory = new CustomWebApplicationFactory { EnvironmentName = environment };
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Options, "https://localhost/api/users/admin/avatar");
        request.Headers.Add("Origin", origin);
        request.Headers.Add("Access-Control-Request-Method", "POST");
        request.Headers.Add("Access-Control-Request-Headers", "authorization,content-type");
        using var response = await client.SendAsync(request);
        Assert.IsFalse(response.Headers.Contains("Access-Control-Allow-Credentials"));
        Assert.AreEqual(allowed, response.Headers.Contains("Access-Control-Allow-Origin"));
        if (!allowed) return;
        Assert.IsFalse(response.Headers.Contains("Strict-Transport-Security"));
        Assert.AreEqual(origin, response.Headers.GetValues("Access-Control-Allow-Origin").Single());
        var headers = string.Join(",", response.Headers.GetValues("Access-Control-Allow-Headers"));
        StringAssert.Contains(headers, "Authorization");
        Assert.DoesNotContain("*", headers);
        var methods = string.Join(",", response.Headers.GetValues("Access-Control-Allow-Methods"));
        StringAssert.Contains(methods, "POST");
        Assert.DoesNotContain("TRACE", methods);
    }
}
