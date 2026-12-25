using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using PuddingHost.Hosting;
using PuddingPlatform.Services;

namespace PuddingWebApiTests;

[TestClass]
[TestCategory("Component.PuddingWebApi")]
[DoNotParallelize]
public sealed class WorkbenchStartupTests
{
    private static CustomWebApplicationFactory CreateFactory() => new(services =>
    {
        // Exercise a host that requires login by default. Only the browser has a token,
        // so remove the shared test factory's synthetic admin identity on internal calls.
        services.PostConfigure<AuthorizationOptions>(options => options.FallbackPolicy ??= options.DefaultPolicy);
        services.AddHttpClient<PlatformApiClient>(client => client.DefaultRequestHeaders.Authorization = null);
    });

    [TestMethod]
    public async Task ColdStart_LoadsBundleWithoutCredentials_ButRequiresLoginForSessions()
    {
        // A clean CI build may have no frontend dist. Exercise the physical Desktop bundle path.
        var directory = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "wwwroot", "admin"));
        var script = Path.Combine(directory.FullName, $"startup-{Guid.NewGuid():N}.js");
        const string contents = "window.workbenchLoaded = true;";
        await File.WriteAllTextAsync(script, contents);
        try
        {
            using var factory = CreateFactory();
            using var client = factory.CreateClient();
            Assert.AreEqual(contents, await client.GetStringAsync($"/admin/{Path.GetFileName(script)}"));
            using var sessions = await client.GetAsync("/api/sessions?workspaceId=default");
            Assert.AreEqual(HttpStatusCode.Unauthorized, sessions.StatusCode);
            using var inner = await client.GetAsync("/api/session/workspace/default");
            Assert.AreEqual(HttpStatusCode.Unauthorized, inner.StatusCode);
        }
        finally
        {
            File.Delete(script);
        }
    }

    [TestMethod]
    public async Task SignedInStartup_SessionsAndAgentStatusUseCallerOnInternalRequest()
    {
        using var factory = CreateFactory();
        factory.RegisterWorkspaceTestAdmin();
        factory.Services.GetRequiredService<IPuddingServerAddressAccessor>().SetBoundAddresses(["http://localhost"]);
        using var client = factory.CreateClient();
        JwtHelper.SetBearerToken(client);

        foreach (var path in new[] { "/api/sessions?workspaceId=default", "/api/workspaces/default/agents/status" })
        {
            using var response = await client.GetAsync(path);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, path);
            var data = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.AreEqual(JsonValueKind.Array, data.ValueKind, path);
        }
    }
}
