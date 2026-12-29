using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using PuddingAgent.Services;
using PuddingAgent.Services.Events;
using PuddingCode.Abstractions;
using PuddingCode.Models;
using PuddingCode.Runtime;
using PuddingPlatform.Data;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services;
using PuddingPlatform.Services.AgentChat;
using PuddingRuntime.Services.Background;
using PuddingRuntime.Services.Events;
using PuddingRuntime.Services.Messaging;

namespace PuddingWebApiTests;

/// <summary>
/// 测试用 WebApplicationFactory。
/// 替换真实 DB 为 SQLite 内存数据库，跳过 P2P/Cron 等后台服务。
/// </summary>
public sealed class CustomWebApplicationFactory : WebApplicationFactory<Program>
{
    private SqliteConnection? _platformConnection;
    private bool _loopback;
    public string EnvironmentName { get; init; } = "Testing";

    public void UseLoopbackHttp()
    {
        _loopback = true;
        UseKestrel(0);
    }
    public void UseLoopbackHttps(System.Security.Cryptography.X509Certificates.X509Certificate2 certificate)
    {
        _loopback = true;
        UseKestrel(options => options.Listen(System.Net.IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)));
    }

    private readonly string? _previousDataRoot;
    private readonly string _dataRoot;
    private readonly Action<IServiceCollection>? _configureServices;

    public CustomWebApplicationFactory() : this(null) { }

    public void RegisterWorkspaceTestAdmin()
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        db.AppUsers.Add(new AppUserEntity
        {
            UserId = "admin", Username = "admin", Email = "admin@example.test", UserType = UserType.Admin,
            TokenVersion = JwtHelper.TestVersion,
        });
        db.SaveChanges();
    }

    public CustomWebApplicationFactory(Action<IServiceCollection>? configureServices)
    {
        _configureServices = configureServices;
        _previousDataRoot = Environment.GetEnvironmentVariable("PUDDING_DATA_ROOT");
        _dataRoot = Path.Combine(Path.GetTempPath(), "pudding-webapi-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dataRoot);
        SeedSecurityConfig(_dataRoot);
        Environment.SetEnvironmentVariable("PUDDING_DATA_ROOT", _dataRoot);
    }

    /// <summary>
    /// 落盘 <c>config/security.json</c>：登录态 JWT 密钥只来自配置（生产代码已无硬编码兜底），
    /// 这里写入与 <see cref="JwtHelper.TestKey"/> 相同的确定性密钥，让测试令牌可被宿主校验通过。
    /// </summary>
    private static void SeedSecurityConfig(string dataRoot)
    {
        var configDir = Path.Combine(dataRoot, "config");
        Directory.CreateDirectory(configDir);
        File.WriteAllText(
            Path.Combine(configDir, "security.json"),
            $$"""
            {
              "jwt": {
                "issuer": "pudding-platform",
                "audience": "pudding-admin",
                "expiryHours": 168,
                "key": "{{JwtHelper.TestKey}}"
              },
              "keyVault": {
                "mode": "local-file",
                "masterKeyRef": "local"
              }
            }
            """);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(EnvironmentName);

        builder.ConfigureServices(services =>
        {
            RemoveCronHostedService(services);
            RemoveHostedService<EventIngressBridge>(services);
            RemoveHostedService<EventDispatcher>(services);
            RemoveHostedService<MessageDeliveryDispatcher>(services);
            RemoveHostedService<SubconsciousWorkerService>(services);
        // 这个后台服务会对"共享数据根下的真实索引库"做分批回收；测试必须把它摘掉，
        // 否则一旦测试进程活过启动延迟，就会对 D:\Data 下的生产索引库执行写操作。
        // 不能依赖"生产库当前 auto_vacuum=0 所以是空操作"这种临时状态来兜底。
        RemoveHostedService<PuddingRuntime.Services.CodeIndexStorageMaintenanceService>(services);
            RemoveHostedService<ChatExecutionWorker>(services);

            services.RemoveAll<IP2pDiscoveryService>();
            services.AddSingleton<IP2pDiscoveryService, NoOpP2pDiscoveryService>();
            services.RemoveAll<ILlmInvocationService>();
            services.AddSingleton<ILlmInvocationService, NoOpLlmInvocationService>();

            services.RemoveAll<DbContextOptions<PlatformDbContext>>();
            services.RemoveAll<PlatformDbContext>();
            services.RemoveAll<IDbContextFactory<PlatformDbContext>>();

            // 共享缓存的内存库：每个 DbContext 用**独立连接**连到同一个库。
            // 之前是把同一个 SqliteConnection 实例交给所有 DbContext（单例），
            // 于是后台事件写入与请求内写入会挤在一条物理连接上，触发
            // `SQLite Error 1: cannot start a transaction within a transaction`
            // （实测见 PuddingWebApiTests 的 4 条失败，栈落在 ConversationEventStore.AppendAsync）。
            // keep-alive 连接保证内存库在整个测试期间不被回收。
            var platformConnectionString = $"Data Source=file:pudding-webapi-{Guid.NewGuid():N}?mode=memory&cache=shared";
            _platformConnection = new SqliteConnection(platformConnectionString);
            _platformConnection.Open();

            services.AddSingleton(_platformConnection);

            services.AddDbContextFactory<PlatformDbContext>(options =>
            {
                options.UseSqlite(platformConnectionString)
                       .ConfigureWarnings(w => w.Ignore(RelationalEventId.AmbientTransactionWarning));
            }, ServiceLifetime.Singleton);

            // ADR-043 统计闭环服务注册
            services.AddSingleton<TokenUsageNormalizer>();
            services.AddSingleton<TokenUsageRecorder>();
            services.AddSingleton<TokenUsageRebuildService>();

            // Internal calls must use this factory only. Kestrel has no TestServer handler.
            services.AddHttpClient<PlatformApiClient>(client =>
            {
                client.BaseAddress = _loopback ? ClientOptions.BaseAddress : new Uri("http://localhost");
                client.Timeout = TimeSpan.FromSeconds(30);
                client.DefaultRequestHeaders.Authorization =
                    new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", JwtHelper.GenerateToken());
            }).ConfigurePrimaryHttpMessageHandler(() => _loopback
                ? new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false }
                : Server.CreateHandler());
            _configureServices?.Invoke(services);
        });
    }

    protected override IHost CreateHost(IHostBuilder builder)
    {
        builder.UseEnvironment(EnvironmentName);
        // Development 默认加载的清单会指向源码中不存在的 PuddingAgent/wwwroot。
        // API 测试只使用输出目录里的实体文件，与宿主的静态文件中间件保持一致。
        if (EnvironmentName == Environments.Development)
            builder.ConfigureHostConfiguration(config => config.AddInMemoryCollection(
                new Dictionary<string, string?> { [WebHostDefaults.StaticWebAssetsKey] = string.Empty }));

        var host = base.CreateHost(builder);

        using var scope = host.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        context.Database.EnsureCreated();

        return host;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _platformConnection?.Dispose();
            _platformConnection = null;

            Environment.SetEnvironmentVariable("PUDDING_DATA_ROOT", _previousDataRoot);
        }

        base.Dispose(disposing);

        if (disposing)
        {
            try
            {
                if (Directory.Exists(_dataRoot))
                    Directory.Delete(_dataRoot, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private static void RemoveCronHostedService(IServiceCollection services)
    {
        RemoveHostedService<PuddingPlatform.Services.Scheduling.WorkspaceAutomationScheduleWorker>(services);
    }

    private static void RemoveHostedService<THostedService>(IServiceCollection services)
    {
        var descriptors = services
            .Where(d => d.ServiceType == typeof(IHostedService)
                        && (d.ImplementationType == typeof(THostedService)
                            || d.ImplementationInstance?.GetType() == typeof(THostedService)
                            || d.ImplementationFactory?.Method.ReturnType == typeof(THostedService)))
            .ToList();

        foreach (var descriptor in descriptors)
            services.Remove(descriptor);
    }

    private sealed class NoOpP2pDiscoveryService : IP2pDiscoveryService
    {
        public event EventHandler<PeerNode>? PeerDiscovered;

        public event EventHandler<PeerNode>? PeerLost;

        public Task StartAsync(CancellationToken ct) => Task.CompletedTask;

        public Task StopAsync() => Task.CompletedTask;

        public IReadOnlyList<PeerNode> GetPeers() => [];
    }

    private sealed class NoOpLlmInvocationService : ILlmInvocationService
    {
        public Task<LlmInvocationResult> InvokeAsync(
            LlmInvocationRequest request,
            CancellationToken ct = default)
            => Task.FromResult(new LlmInvocationResult
            {
                Success = true,
                ReplyText = "{}",
            });

        public async IAsyncEnumerable<StreamDelta> InvokeStreamAsync(
            LlmInvocationRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            yield break;
        }
    }
}
