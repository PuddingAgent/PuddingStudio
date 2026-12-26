using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingCode.Configuration;
using PuddingPlatform.Controllers.Api;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Models;

namespace PuddingPlatformTests.Services;

[TestClass]
[TestCategory("Component.PuddingPlatform")]
public sealed class ModelPoolServiceTests
{
    private sealed class FakeSystemCliDiscovery : ISystemCliDiscovery
    {
        public IReadOnlyDictionary<string, string> Models { get; set; } =
            new Dictionary<string, string> { ["manual"] = "collision", ["found"] = "Found" };
        public IReadOnlyList<SystemCliTool> Scan() =>
            [new("codex", "Codex", true, "private-exe", "private-node"), new("claude", "Claude", false, null, null)];
        public Task<IReadOnlyDictionary<string, string>> ProbeAsync(CliProvider provider, CancellationToken ct) =>
            Task.FromResult(Models);
    }

    private static readonly CliProvider Provider = new()
    {
        ProviderId = "shared", Driver = "codex", Name = "CLI", IsEnabled = true, MaxConcurrent = 3,
        DesktopAccount = true,
        Models = [new() { ModelId = "manual", Name = "Manual", CapabilityTags = ["code"], MaxConcurrent = 2,
            DefaultParameters = new() { ReasoningEffort = "high", Extra = new() {
                ["sample"] = JsonSerializer.SerializeToElement("private-default") } },
            PriceWindows = [new() { WindowKey = "night", StartLocalTime = "22:00", EndLocalTime = "06:00" }] }]
    };

    private static readonly ModelPool Pool = new()
    {
        PoolId = "custom", Name = "Pool", RoutingStrategy = "weighted_rr", AgentAcquisitionMode = "reuse_resident_only",
        Members = [new() { MemberId = "one", SourceKind = "cli", ProviderId = "shared", ModelId = "manual",
            Parameters = new() { ThinkingMode = "enabled", MaxOutputTokens = 1200 } }]
    };

    private readonly FakeSystemCliDiscovery discovery = new();
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("model-pool-");
    private PuddingDataPaths paths = null!;
    private CliProviderService cli = null!;
    private UnifiedModelCatalog catalog = null!;
    private GlobalModelPoolService global = null!;
    private WorkspaceModelPoolStore local = null!;
    private ModelPoolResolver resolver = null!;
    private PlatformDbContextFactory factory = null!;

    [TestInitialize]
    public async Task Initialize()
    {
        paths = PuddingDataPaths.FromRoot(root.FullName);
        cli = new(paths, discovery);
        catalog = new(new(paths, NullLogger<LlmProviderFileService>.Instance), cli);
        global = new(paths, catalog);
        factory = new(new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlite($"Data Source={Path.Combine(root.FullName, "platform.db")};Pooling=False").Options);
        local = new(factory, catalog);
        resolver = new(global, local, catalog);
        await using var db = factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        await WorkspaceModelPoolSchemaBootstrapper.EnsureCreatedAsync(db, NullLogger.Instance);
        await WorkspaceModelPoolSchemaBootstrapper.EnsureCreatedAsync(db, NullLogger.Instance);
    }

    [TestCleanup]
    public void Cleanup() => root.Delete(true);

    [TestMethod]
    public async Task CliRoundTripRefreshPreservesManualAndEditsAndFailurePreservesCache()
    {
        var created = await cli.SaveAsync(null, Provider);
        Assert.AreEqual("private-exe", created.Executable);
        Assert.AreEqual("private-node", created.Node);
        var refreshed = await cli.RefreshAsync("shared");
        Assert.IsNotNull(refreshed.LastDiscoveredAtUtc);
        Assert.HasCount(2, refreshed.Models);
        Assert.AreEqual("Manual", refreshed.Models[0].Name);
        Assert.AreEqual("discovered", refreshed.Models[1].Source);
        refreshed.Models[1] = refreshed.Models[1] with { MaxConcurrent = 5, Enabled = false, Name = "Edited" };
        await cli.SaveAsync("shared", refreshed);
        var edited = (await cli.RefreshAsync("shared")).Models[1];
        Assert.AreEqual("Edited", edited.Name);
        Assert.IsFalse(edited.Enabled);
        Assert.AreEqual(5, edited.MaxConcurrent);
        discovery.Models = new Dictionary<string, string>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => cli.RefreshAsync("shared"));
        Assert.HasCount(2, (await new CliProviderService(paths, discovery).GetAsync("shared")).Models);
        discovery.Models = new Dictionary<string, string> { ["next"] = "New" };
        var next = await cli.RefreshAsync("shared");
        CollectionAssert.AreEqual(new[] { "manual", "next" }, next.Models.Select(x => x.ModelId).ToArray());
        var rebound = await cli.SaveAsync("shared", next with { DesktopAccount = false });
        Assert.IsNull(rebound.LastDiscoveredAtUtc);
        Assert.AreEqual("manual", rebound.Models.Single().ModelId);
        await cli.SaveAsync("shared", rebound with { IsEnabled = false });
        Assert.IsFalse((await catalog.ListAsync()).Any(x => x.IsAvailable));
        await Assert.ThrowsAsync<ModelConfigException>(() => cli.RefreshAsync("shared"));
        await cli.DeleteAsync("shared");
        Assert.IsEmpty(await cli.ListAsync());
    }

    [TestMethod]
    public async Task CliValidationRejectsUntrustedLaunchSettingsAndInvalidModels()
    {
        var model = Provider.Models.Single();
        foreach (var invalid in new[]
        {
            Provider with { Driver = "other" }, Provider with { Driver = "claude" },
            Provider with { Node = "arbitrary" }, Provider with { Executable = "arbitrary" },
            Provider with { MaxConcurrent = 0 }, Provider with { Models = [model, model] },
            Provider with { Models = [model with { Source = "discovered" }] },
            Provider with { Models = [model with { MaxConcurrent = -1 }] },
            Provider with { Models = [model with { PriceWindows = [new() { WindowKey = "bad" }] }] }
        })
            await Assert.ThrowsAsync<ModelConfigException>(() => cli.SaveAsync(null, invalid));
        Assert.IsEmpty(await cli.ListAsync());
        await Task.WhenAll(Enumerable.Range(1, 8).Select(i => cli.SaveAsync(null, Provider with { ProviderId = $"p{i}" })));
        Assert.HasCount(8, await cli.ListAsync());
        await Assert.ThrowsAsync<ModelConfigConflictException>(() => cli.SaveAsync(null, Provider with { ProviderId = "p1" }));
    }

    [TestMethod]
    public async Task InvalidExistingConfigurationIsNeverReplacedWithDefaults()
    {
        await global.ListAsync();
        var path = paths.SystemConfigFile("model.pools.json");
        await File.WriteAllTextAsync(path, "null");
        await Assert.ThrowsAsync<InvalidDataException>(() => global.SaveAsync(null, Pool with { Members = [] }));
        Assert.AreEqual("null", await File.ReadAllTextAsync(path));
        await File.WriteAllTextAsync(path, "{");
        await Assert.ThrowsAsync<JsonException>(() => global.ListAsync());
        Assert.AreEqual("{", await File.ReadAllTextAsync(path));
    }

    [TestMethod]
    public async Task MixedCatalogUsesTriplesAndKeepsPrivateConfigurationOutOfJson()
    {
        await cli.SaveAsync(null, Provider);
        var path = paths.SystemConfigFile("llm.providers.json");
        await AtomicFileWriter.WriteJsonAsync(path, new PuddingLlmProvidersConfig
        {
            Providers = [new() { ProviderId = "shared", Name = "API", BaseUrl = "https://private-endpoint.invalid",
                ApiKey = "private-key", ApiKeyRef = "private-ref", MaxConcurrentRequests = 7,
                Models = [new() { ModelId = "manual", Protocol = "openai", Name = "Model", CapabilityTags = ["text"] },
                    new() { ModelId = "old", Protocol = "responses", IsDeprecated = true }] }]
        });
        var before = await File.ReadAllTextAsync(path);
        var models = await catalog.ListAsync();
        Assert.HasCount(3, models);
        Assert.AreEqual(7, models.Single(x => x.SourceKind == "api" && x.IsAvailable).MaxConcurrent);
        Assert.IsFalse(models.Single(x => x.ModelId == "old").IsAvailable);
        var item = models.Single(x => x.SourceKind == "cli");
        Assert.AreEqual(3, item.ProviderMaxConcurrent);
        Assert.AreEqual(2, item.MaxConcurrent);
        Assert.AreEqual("night", item.PriceWindows.Single().WindowKey);
        Assert.AreEqual("code", item.CapabilityTags.Single());
        var json = JsonSerializer.Serialize(models, JsonSerializerOptions.Web);
        Assert.DoesNotContain("private-", json);
        Assert.DoesNotContain("desktopAccount", json);
        Assert.AreEqual(before, await File.ReadAllTextAsync(path));
    }

    [TestMethod]
    public async Task CatalogNormalizesNullModelCollectionsFromLiveProviderConfig()
    {
        // 既有 llm.providers.json 里 fastrouter 等模型的 priceWindows 显式写成 null；公开目录契约声明数组，
        // 且模型池路由会读取 PriceWindows，不能把 null 透传出去。
        await cli.SaveAsync(null, Provider);
        var path = paths.SystemConfigFile("llm.providers.json");
        await AtomicFileWriter.WriteJsonAsync(path, new PuddingLlmProvidersConfig
        {
            Providers = [new() { ProviderId = "fastrouter", Name = "FastRouter", BaseUrl = "https://fastrouter.invalid",
                MaxConcurrentRequests = 5, Models = [new() { ModelId = "gpt-6-astra", Protocol = "openai",
                    Name = "GPT-6 Astra", CapabilityTags = null!, PriceWindows = null! }] }]
        });
        var models = await catalog.ListAsync();
        var apiModel = models.Single(x => x.SourceKind == "api");
        Assert.IsNotNull(apiModel.CapabilityTags);
        Assert.IsEmpty(apiModel.CapabilityTags);
        Assert.IsNotNull(apiModel.PriceWindows);
        Assert.IsEmpty(apiModel.PriceWindows);
        var json = JsonSerializer.Serialize(apiModel, JsonSerializerOptions.Web);
        Assert.DoesNotContain("\"priceWindows\":null", json);
        Assert.DoesNotContain("\"capabilityTags\":null", json);
        var created = await global.SaveAsync(null, Pool);
        Assert.HasCount(1, created.Members);
    }

    [TestMethod]
    public async Task NullCollectionApiModelCanJoinPoolPersistResolveAndOverride()
    {
        var path = paths.SystemConfigFile("llm.providers.json");
        await AtomicFileWriter.WriteJsonAsync(path, new PuddingLlmProvidersConfig
        {
            Providers = [new() { ProviderId = "fastrouter", Name = "FastRouter", BaseUrl = "https://fastrouter.invalid",
                MaxConcurrentRequests = 5, Models = [
                    new() { ModelId = "gpt-6-astra", Protocol = "openai", Name = "GPT-6 Astra",
                        CapabilityTags = null!, PriceWindows = null! },
                    new() { ModelId = "gpt-6-mini", Protocol = "openai", Name = "GPT-6 Mini",
                        CapabilityTags = ["text"], PriceWindows = [] }] }]
        });
        var apiPool = Pool with { PoolId = "api_mixed", Name = "API 混合池", Members = [
            new() { MemberId = "api-null", SourceKind = "api", ProviderId = "fastrouter", ModelId = "gpt-6-astra" }] };

        var created = await global.SaveAsync(null, apiPool);
        Assert.HasCount(1, created.Members);
        var reloaded = (await new GlobalModelPoolService(paths, catalog).ListAsync())
            .Single(x => x.PoolId == "api_mixed");
        Assert.AreEqual("gpt-6-astra", reloaded.Members.Single().ModelId);
        var resolved = await resolver.ResolveAsync("default", "api_mixed");
        Assert.IsNotNull(resolved);
        var candidate = resolved!.Candidates.Single();
        Assert.IsNotNull(candidate.Model.CapabilityTags);
        Assert.IsEmpty(candidate.Model.CapabilityTags);
        Assert.IsNotNull(candidate.Model.PriceWindows);
        Assert.IsEmpty(candidate.Model.PriceWindows);

        var workspacePool = await local.SaveAsync("default", null, apiPool with { Name = "工作区覆盖" });
        Assert.AreEqual(1L, workspacePool.Version);
        var overridden = await resolver.ResolveAsync("default", "api_mixed");
        Assert.AreEqual("工作区覆盖", overridden!.Pool.Name);
        Assert.HasCount(1, overridden.Candidates);

        var valid = (await catalog.ListAsync()).Single(x => x.ModelId == "gpt-6-mini");
        CollectionAssert.AreEqual(new[] { "text" }, valid.CapabilityTags.ToArray());
        Assert.IsNotNull(valid.PriceWindows);
        Assert.IsEmpty(valid.PriceWindows);
    }

    [TestMethod]
    public async Task GlobalDefaultsPersistAndSystemPoolsCannotBeDeletedOrForged()
    {
        var defaults = await global.ListAsync();
        Assert.HasCount(4, defaults);
        Assert.IsTrue(File.Exists(paths.SystemConfigFile("model.pools.json")));
        var coding = defaults.Single(x => x.AllowCodeWrite);
        await Assert.ThrowsAsync<ModelConfigException>(() => global.DeleteAsync(coding.PoolId));
        await global.SaveAsync(coding.PoolId, coding with { IsSystem = false, IsEnabled = false });
        await Assert.ThrowsAsync<ModelConfigException>(() => global.SaveAsync(null, Pool));
        await cli.SaveAsync(null, Provider);
        var created = await global.SaveAsync(null, Pool with { IsSystem = true });
        Assert.IsFalse(created.IsSystem);
        var loaded = await new GlobalModelPoolService(paths, catalog).ListAsync();
        Assert.HasCount(5, loaded);
        Assert.IsTrue(loaded.Any(x => x.PoolId == coding.PoolId && x.IsSystem && !x.IsEnabled));
        await global.DeleteAsync(Pool.PoolId);
        Assert.HasCount(4, await global.ListAsync());
    }

    [TestMethod]
    public async Task WorkspaceOverrideIsIsolatedVersionedAndRestoresLatestGlobal()
    {
        await cli.SaveAsync(null, Provider);
        await global.SaveAsync(null, Pool);
        var row = await local.SaveAsync("a", null, Pool with { Name = "Local" });
        Assert.AreEqual(1L, row.Version);
        Assert.IsNotNull(row.UpdatedAtUtc);
        Assert.AreEqual("workspace", row.Scope);
        await Assert.ThrowsAsync<ModelConfigConflictException>(() => local.SaveAsync("a", null, Pool));
        var updated = await local.SaveAsync("a", row.PoolId, row with { Name = "New" });
        Assert.AreEqual(2L, updated.Version);
        await Assert.ThrowsAsync<ModelConfigConflictException>(() => local.SaveAsync("a", row.PoolId, row));
        await Assert.ThrowsAsync<ModelConfigConflictException>(() => local.DeleteAsync("a", row.PoolId, 1));
        await global.SaveAsync(Pool.PoolId, Pool with { Name = "Global" });
        var effective = await resolver.ResolveAsync("a", Pool.PoolId);
        Assert.IsNotNull(effective);
        Assert.AreEqual("New", effective.Pool.Name);
        Assert.AreEqual(2L, effective.Pool.Version);
        Assert.AreEqual(updated.UpdatedAtUtc, effective.Pool.UpdatedAtUtc);
        Assert.AreEqual("high", effective.Candidates.Single().Parameters.ReasoningEffort);
        Assert.AreEqual("enabled", effective.Candidates.Single().Parameters.ThinkingMode);
        Assert.AreEqual("Global", (await resolver.ResolveAsync("b", Pool.PoolId))!.Pool.Name);
        await local.DeleteAsync("a", Pool.PoolId, 2);
        Assert.AreEqual("Global", (await resolver.ResolveAsync("a", Pool.PoolId))!.Pool.Name);
        await local.SaveAsync("a", null, Pool with { PoolId = "only-a" });
        Assert.IsNull(await resolver.ResolveAsync("b", "only-a"));
        await cli.DeleteAsync("shared");
        Assert.IsEmpty((await resolver.ResolveAsync("a", "only-a"))!.Candidates);
        await local.DeleteAsync("a", "only-a", 1);
        Assert.IsNull(await resolver.ResolveAsync("a", "only-a"));
    }

    [TestMethod]
    public async Task HttpSeparatesAdminWorkspaceWriterAndReader()
    {
        await using var db = factory.CreateDbContext();
        var ws = await db.Workspaces.SingleAsync(w => w.WorkspaceId == "default");
        foreach (var (id, level) in new[] { ("reader", WorkspaceAccessPolicy.ReadOnly), ("writer", WorkspaceAccessPolicy.Write) })
        {
            var user = new AppUserEntity { UserId = id, Username = id, Email = id + "@example.test" };
            db.WorkspaceMembers.Add(new() { User = user, Workspace = ws, AccessLevel = level });
        }
        await db.SaveChangesAsync();

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(cli);
        builder.Services.AddSingleton<IUnifiedModelCatalog>(catalog);
        builder.Services.AddSingleton(global);
        builder.Services.AddSingleton(local);
        builder.Services.AddSingleton<IModelPoolResolver>(resolver);
        builder.Services.AddScoped(_ => factory.CreateDbContext());
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.AddAuthentication("fixture").AddCookie("fixture");
        builder.Services.AddAuthorization();
        builder.Services.AddControllers(o => o.Filters.Add<WorkspaceRouteAuthorizationFilter>(order: -3000))
            .AddApplicationPart(typeof(CliProvidersController).Assembly);
        await using var app = builder.Build();
        app.UseRouting();
        app.UseAuthentication();
        app.Use(async (ctx, next) =>
        {
            var actor = ctx.Request.Headers["fixture-user"].Single()!;
            ctx.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, actor),
                new Claim(ClaimTypes.Role, actor)], "fixture"));
            await next();
        });
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        const string providers = "/api/llm/cli-providers";
        const string pools = "/api/llm/model-pools";
        const string workspace = "/api/workspaces/default/model-pools";

        async Task<string> Send(string user, HttpMethod method, string url, HttpStatusCode expected, object? body = null)
        {
            using var request = new HttpRequestMessage(method, url);
            request.Headers.Add("fixture-user", user);
            if (body != null) request.Content = JsonContent.Create(body);
            using var response = await client.SendAsync(request);
            var json = await response.Content.ReadAsStringAsync();
            Assert.AreEqual(expected, response.StatusCode, $"{user} {method} {url} {json}");
            return json;
        }

        await Send("writer", HttpMethod.Get, providers, HttpStatusCode.Forbidden);
        await Send("reader", HttpMethod.Post, providers + "/scan", HttpStatusCode.Forbidden);
        await Send("admin", HttpMethod.Post, providers + "/scan", HttpStatusCode.OK);
        await Send("admin", HttpMethod.Post, providers, HttpStatusCode.OK, Provider);
        await Send("admin", HttpMethod.Post, providers + "/shared/refresh", HttpStatusCode.OK);
        var publicJson = await Send("reader", HttpMethod.Get, "/api/llm/model-catalog", HttpStatusCode.OK);
        Assert.DoesNotContain("private-", publicJson);
        Assert.Contains("manual", publicJson);
        await Send("writer", HttpMethod.Post, pools, HttpStatusCode.Forbidden, Pool);
        await Send("admin", HttpMethod.Post, pools, HttpStatusCode.OK, Pool);
        await Send("reader", HttpMethod.Get, pools, HttpStatusCode.OK);
        await Send("reader", HttpMethod.Get, workspace, HttpStatusCode.OK);
        var preview = await Send("reader", HttpMethod.Get, workspace + "/custom/candidates", HttpStatusCode.OK);
        Assert.Contains("manual", preview);
        Assert.DoesNotContain("private-", preview);
        Assert.DoesNotContain("parameters", preview);
        await Send("reader", HttpMethod.Post, workspace, HttpStatusCode.Forbidden, Pool);
        await Send("writer", HttpMethod.Post, workspace, HttpStatusCode.BadRequest, Pool with { MaxConcurrent = 0 });
        await Send("writer", HttpMethod.Post, workspace, HttpStatusCode.OK, Pool);
        await Send("writer", HttpMethod.Post, workspace, HttpStatusCode.Conflict, Pool);
        await Send("writer", HttpMethod.Put, workspace + "/custom", HttpStatusCode.OK, Pool with { Version = 1 });
        await Send("reader", HttpMethod.Delete, workspace + "/custom?expectedVersion=2", HttpStatusCode.Forbidden);
        await Send("writer", HttpMethod.Delete, workspace + "/custom?expectedVersion=2", HttpStatusCode.NoContent);
        var inherited = await Send("reader", HttpMethod.Get, workspace + "/custom", HttpStatusCode.OK);
        Assert.AreEqual("global", JsonDocument.Parse(inherited).RootElement.GetProperty("scope").GetString());
    }
}
