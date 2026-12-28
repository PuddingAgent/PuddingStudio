using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PuddingPlatform.Data;
using System.Net.Http.Json;
using System.Text.Json;

namespace PuddingWebApiTests;

[TestClass]
[TestCategory("Component.PuddingWebApi")]
public sealed class BootstrapApiControllerTests
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
    };

    [TestMethod]
    public async Task Complete_CreatesAdminProviderAndDefaultModel()
    {
        using var factory = new CustomWebApplicationFactory();
        factory.UseLoopbackHttp();
        using var client = factory.CreateClient();

        var payload = new
        {
            admin = new
            {
                userId = "admin",
                email = "admin@example.com",
                displayName = "Administrator",
                password = "Admin12345",
            },
            provider = new
            {
                mode = "custom",
                providerId = "bootstrap-openai",
                name = "Bootstrap OpenAI",
                // 现行请求契约是「模型级协议」字段（BootstrapProviderRequest.ChatModelProtocol /
                // MemoryModelProtocol，读取处 BootstrapApiController.cs:375,:380）；
                // 旧的 provider 级 `protocol` 不是请求成员，两个协议字段为 null 时产品会
                // 直接拒绝（BootstrapApiController.cs:408）并冒泡为 500。
                chatModelProtocol = "openai",
                memoryModelProtocol = "openai",
                baseUrl = "https://api.example.com/v1",
                apiKey = "test-key",
                chatModelId = "gpt-test",
                memoryModelId = "gpt-test-mini",
            },
            defaults = new
            {
                workspaceName = "默认工作空间",
                agentName = "默认助手",
            },
        };

        var response = await client.PostAsJsonAsync("/api/bootstrap/complete", payload);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<BootstrapCompleteResult>(JsonOpts);
        Assert.IsNotNull(result);
        Assert.AreEqual("ok", result!.Status);
        Assert.AreEqual("admin", result.CurrentAuthority);
        Assert.IsFalse(string.IsNullOrWhiteSpace(result.Token));
        client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", result.Token);
        Assert.AreEqual("bootstrap-openai", result.ProviderId);
        Assert.AreEqual("gpt-test", result.ChatModelId);
        Assert.AreEqual("gpt-test-mini", result.MemoryModelId);

        var providerResponse = await client.GetAsync("/api/llm/providers/bootstrap-openai");
        Assert.AreEqual(HttpStatusCode.OK, providerResponse.StatusCode);
        var provider = await providerResponse.Content.ReadFromJsonAsync<LlmProviderDetail>(JsonOpts);
        Assert.IsNotNull(provider);
        Assert.AreEqual("Bootstrap OpenAI", provider!.Name);
        Assert.IsTrue(provider.Models.Any(m => m.ModelId == "gpt-test" && m.IsDefault));
        Assert.IsTrue(provider.Models.Any(m => m.ModelId == "gpt-test-mini"));

        Assert.IsTrue(provider.Models.All(m => m.MaxContextTokens == 65_536),
            "Bootstrap models should use the bundled context window so the first turn fits.");

        var agentsResponse = await client.GetAsync("/api/workspaces/default/agents");
        Assert.AreEqual(HttpStatusCode.OK, agentsResponse.StatusCode);
        var agents = await agentsResponse.Content.ReadFromJsonAsync<List<WorkspaceAgent>>(JsonOpts);
        Assert.IsNotNull(agents);
        Assert.HasCount(1, agents!);
        Assert.AreEqual("默认助手", agents[0].Name);
        Assert.AreEqual("global:general-assistant", agents[0].SourceTemplateId);
        Assert.AreEqual("bootstrap-openai", agents[0].PreferredProviderId);
        Assert.AreEqual("gpt-test", agents[0].PreferredModelId);
    }

    [TestMethod]
    public async Task DirectOnly_RateLimitsWritesSeparatelyFromStatus()
    {
        using var factory = new CustomWebApplicationFactory();
        factory.UseLoopbackHttp();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "192.0.2.1");
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.GetAsync("/api/bootstrap/status")).StatusCode);
        client.DefaultRequestHeaders.Remove("X-Forwarded-For");
        for (var i = 0; i < 5; i++)
            Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/bootstrap/admin", new { })).StatusCode);
        var denied = await client.PostAsJsonAsync("/api/bootstrap/complete", new { });
        Assert.AreEqual(HttpStatusCode.TooManyRequests, denied.StatusCode);
        Assert.IsNotNull(denied.Headers.RetryAfter);
        Assert.AreEqual(HttpStatusCode.OK, (await client.GetAsync("/api/bootstrap/status")).StatusCode);
    }

    [TestMethod]
    public async Task IssuedTokens_StopWorkingAfterPasswordChangeAndDisable()
    {
        using var factory = new CustomWebApplicationFactory();
        factory.UseLoopbackHttp();
        using var client = factory.CreateClient();
        var created = await client.PostAsJsonAsync("/api/bootstrap/admin", new
        {
            userId = "admin", displayName = "Admin", email = "admin@example.com", password = "Example123"
        });
        created.EnsureSuccessStatusCode();
        var token = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        const string url = "/api/llm/providers";
        Assert.AreEqual(HttpStatusCode.OK, (await client.GetAsync(url)).StatusCode);
        var change = await client.PostAsJsonAsync("/api/account/change-password",
            new { currentPassword = "Example123", newPassword = "Example456" });
        change.EnsureSuccessStatusCode();
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync(url)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/currentUser")).StatusCode);
        client.DefaultRequestHeaders.Authorization = null;
        var login = await client.PostAsJsonAsync("/api/login/account", new { username = "admin", password = "Example456" });
        login.EnsureSuccessStatusCode();
        var next = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        client.DefaultRequestHeaders.Authorization = new("Bearer", next);
        Assert.AreEqual(HttpStatusCode.OK, (await client.GetAsync(url)).StatusCode);
        (await client.PostAsync("/api/login/outLogin", null)).EnsureSuccessStatusCode();
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync(url)).StatusCode);
        client.DefaultRequestHeaders.Authorization = null;
        login = await client.PostAsJsonAsync("/api/login/account", new { username = "admin", password = "Example456" });
        login.EnsureSuccessStatusCode();
        next = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        client.DefaultRequestHeaders.Authorization = new("Bearer", next);
        Assert.AreEqual(HttpStatusCode.OK, (await client.GetAsync(url)).StatusCode);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        await db.AppUsers.Where(u => u.UserId == "admin").ExecuteUpdateAsync(s => s.SetProperty(u => u.IsEnabled, false));
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync(url)).StatusCode);
    }

    private sealed record BootstrapCompleteResult(
        string Status,
        string CurrentAuthority,
        string Token,
        string? ProviderId,
        string? ChatModelId,
        string? MemoryModelId,
        string WorkspaceId
    );

    private sealed record LlmProviderDetail(
        string ProviderId,
        string Name,
        List<LlmModel> Models
    );

    private sealed record LlmModel(
        string ModelId,
        bool IsDefault,
        int MaxContextTokens
    );

    private sealed record WorkspaceAgent(
        string AgentId,
        string Name,
        string? SourceTemplateId,
        string? PreferredProviderId,
        string? PreferredModelId
    );
}
