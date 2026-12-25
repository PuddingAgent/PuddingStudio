using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using PuddingPlatform.Controllers.Api;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PuddingCode.Abstractions;
using PuddingCode.Agents;
using PuddingCode.Configuration;
using PuddingCode.Core;
using PuddingCode.Diagnostics;
using PuddingCode.Models;
using PuddingCode.Observability;
using PuddingCode.Platform;
using PuddingCode.Runtime;
using PuddingCode.Services;
using PuddingCode.Tools;
using PuddingPlatform.Data;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Conversation;
using PuddingPlatform.Services.Execution;
using PuddingPlatform.Services.AgentChat;
using PuddingPlatform.Services.Diagnostics;
using PuddingPlatform.Services.Snapshot;
using PuddingCodeIntelligence;
using PuddingCodeIntelligence.Contracts;
using PuddingPlatform.Services.MessageFabric;
using PuddingPlatform.Services.MessageGateway;
using PuddingPlatform.Services.Mcp;
using PuddingPlatform.Services.TaskPlanning;
using PuddingController;
using PuddingController.Data;
using PuddingController.Services;
using PuddingRuntime;
using PuddingRuntime.Services;
using PuddingRuntime.Services.AgentLoop;
using PuddingRuntime.Services.Background;
using PuddingRuntime.Services.Events;
using PuddingRuntime.Services.Hooks;
using PuddingRuntime.Services.Messaging;
using PuddingRuntime.Services.Observability;
using PuddingPlatform.Services.Reviews;
using PuddingRuntime.Services.Skills;
using PuddingRuntime.Services.SubAgents;
using PuddingRuntime.Services.Tools;
using PuddingRuntime.Services.TaskPlanning;
using PuddingMemoryEngine;
using PuddingMemoryEngine.Data;
using PuddingMemoryEngine.Services;
using PuddingAgent.P2P;
using PuddingFullTextIndex;
using PuddingFullTextIndex.Contracts;
using PuddingFullTextIndex.Infrastructure.Search;
using PuddingFullTextIndex.Infrastructure.Text;
using PuddingAgent.Connectors;
using PuddingAgent.Services.Events;
using PuddingHost.Hosting;
using System.Threading.Channels;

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

        PuddingRuntime.Services.Plugins.HostToolContributions.Register(builder.Services);
        AddPlatformServices(builder, dataPaths, aspnetcoreEnvironment);
        builder.Services.Configure<MvcOptions>(options =>
        {
            options.Conventions.Add(new LegacyControlPlaneAuthorization());
            options.Filters.Add<WorkspaceRouteAuthorizationFilter>(order: -3000);
        });
        builder.Services.AddSingleton<IAuthorizationMiddlewareResultHandler, WorkspaceAuthorizationResultHandler>();
        builder.Services.AddAccountSecurity(builder.Configuration, dataPaths.DataRoot);
        builder.Services.AddSingleton<IReviewJobByGoalObjectiveReader>(sp => sp.GetRequiredService<ReviewJobStore>());
        builder.Services.AddSingleton<IReviewCompletionReader>(sp => sp.GetRequiredService<ReviewCompletionProjection>());
        AddManagedWorkBudgetBinding(builder);
        AddPluginWorkspaceEvents(builder);
        builder.Services.AddSingleton<PuddingPlatform.Services.Eventing.DreamEventConsumer>();
        builder.Services.AddSingleton<PuddingCode.Abstractions.IDreamEvidenceSource>(
            sp => sp.GetRequiredService<PuddingPlatform.Services.Eventing.DreamEventConsumer>());
        if (bootstrapConfiguration.GetValue<bool>("Subconscious:EnableWorker"))
            builder.Services.AddHostedService<PuddingHost.Services.DreamSubscriptionWorker>();
        PuddingPlatform.Services.AgentWork.AgentWorkServiceCollectionExtensions.AddAgentWorkApi(builder.Services);
        builder.Services.AddSingleton<Pudding.ToolPlugins.Contracts.IPluginAgentApiLeaseFactory, PuddingPlatform.Services.Plugins.PluginAgentApiLeaseFactory>();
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
        return builder;
    }

}
