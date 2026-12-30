using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using PuddingCode.Configuration;
using PuddingHost.Hosting;
using PuddingPlatform;
using PuddingPlatform.Controllers.Api;

namespace PuddingAgent.Services;

/// <summary>
/// Owns the host composition root registrations that previously lived in Program.cs.
/// Registration order is preserved while the groups expose their architectural boundary.
/// </summary>
public static partial class PuddingServiceCollectionExtensions
{
    public static WebApplicationBuilder AddPuddingApplicationServices(
        this WebApplicationBuilder builder,
        PuddingDataPaths dataPaths,
        IConfiguration bootstrapConfiguration,
        string aspnetcoreEnvironment,
        PuddingHostOptions hostOptions,
        StartupPhaseTracker? phases = null)
    {
        // 出站 HTTP 统一 UA 采用「逐点注册」（见 Connectors/Platform/Runtime 各 AddHttpClient）。
        // 注意：不要改回 ConfigureHttpClientDefaults 全局 AddHttpMessageHandler —— 实测会让
        // PuddingWebApiTests 引入 48 项回归（失败 6 → 54），疑似波及测试宿主基础设施的 HttpClient。

        var profile = HostedServiceProfiles.Read(builder.Configuration);
        var applicationStart = builder.Services.Count;
        builder.Services.AddHostedService<ConnectorHostLifecycleService>();
        PuddingRuntime.Services.Plugins.HostToolContributions.Register(builder.Services);
        AddPlatformServices(builder, dataPaths, aspnetcoreEnvironment);
        builder.Services.Configure<MvcOptions>(options =>
        {
            options.Conventions.Add(new LegacyControlPlaneAuthorization());
            options.Filters.Add<WorkspaceRouteAuthorizationFilter>(order: -3000);
        });
        builder.Services.AddWorkspaceAccess(builder.Configuration, dataPaths);
        AddManagedWorkBudgetBinding(builder);
        AddPluginWorkspaceEvents(builder);
        builder.Services.AddDreamEvents();
        if (bootstrapConfiguration.GetValue<bool>("Subconscious:EnableWorker"))
            builder.Services.AddHostedService<PuddingHost.Services.DreamSubscriptionWorker>();
        builder.Services.AddAgentWorkPorts();
        PuddingRuntime.Operators.PublicApi.OperatorServiceCollectionExtensions.AddPublicOperators(builder.Services);
        phases?.Mark(StartupPhases.ServicesPlatform);
        AddRuntimeServices(builder, dataPaths, bootstrapConfiguration);
        phases?.Mark(StartupPhases.ServicesRuntime);
        AddConnectorServices(builder);
        phases?.Mark(StartupPhases.ServicesConnectors);
        AddBootstrapServices(builder, dataPaths);
        phases?.Mark(StartupPhases.ServicesBootstrap);
        AddBrowserBridgeServices(builder, hostOptions);
        phases?.Mark(StartupPhases.ServicesBrowser);
        profile.Apply(builder.Services, applicationStart);
        return builder;
    }
}
