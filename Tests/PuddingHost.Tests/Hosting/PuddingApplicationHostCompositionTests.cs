using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using PuddingPlatform.Controllers.Api;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using PuddingAuthentication;
using PuddingCode.Configuration;
using PuddingCode.Tasks;
using PuddingHost.Hosting;
using PuddingPlatform.Services;
using PuddingPlatform.Services.Scheduling;
using PuddingRuntime.Services;
using PuddingRuntime.Services.AgentLoop;
using PuddingRuntime.Services.Skills;
using PuddingRuntime.Services.Skills.Telemetry;
using PuddingRuntime.Services.TaskTools;
using PuddingRuntime.Services.Tools;

namespace PuddingHost.Tests.Hosting;

[Collection("Pudding application host composition")]
public sealed class PuddingApplicationHostCompositionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChatAndBalanceHonorTheSameModelProxySetting(bool useProxy)
    {
        var root = Directory.CreateTempSubdirectory("pudding-model-proxy-");
        try
        {
            var options = PuddingHostOptionsFactory.ForDesktopChild([
                "--desktop-child", "--desktop-parent-pid", Environment.ProcessId.ToString(),
                "--data-root", root.FullName, "--urls", "http://0.0.0.0:18080"]);
            var builder = PuddingApplicationHost.CreateBuilder(
                [$"--DirectLlm:Transport:UseProxy={useProxy}"], options);
            await using var app = PuddingApplicationHost.Build(builder);
            var clients = app.Services.GetRequiredService<IHttpClientFactory>();
            var handlers = app.Services.GetRequiredService<IHttpMessageHandlerFactory>();
            foreach (var name in new[] { "DirectLlm", DeepSeekLlmBalanceProvider.BalanceHttpClientName })
            {
                var inner = handlers.CreateHandler(name);
                while (inner is DelegatingHandler wrapper) inner = wrapper.InnerHandler!;
                var sockets = Assert.IsType<SocketsHttpHandler>(inner);
                Assert.Equal(useProxy, sockets.UseProxy);
                Assert.False(sockets.AllowAutoRedirect);
                Assert.NotNull(sockets.ConnectCallback);
                using var client = clients.CreateClient(name);
                await Assert.ThrowsAsync<PuddingCode.Diagnostics.OutboundAddressBlockedException>(
                    () => client.GetAsync("https://198.18.1.44/"));
            }
        }
        finally
        {
            Serilog.Log.CloseAndFlush();
            root.Delete(true);
        }
    }

    [Fact]
    public async Task DesktopChild_AccountSecurity_SharesChallengesAcrossRequestsAndUsesHostDataRoot()
    {
        var root = Directory.CreateTempSubdirectory("pudding-account-");
        try
        {
            var options = PuddingHostOptionsFactory.ForDesktopChild([
                "--desktop-child", "--desktop-parent-pid", Environment.ProcessId.ToString(),
                "--data-root", root.FullName, "--urls", "http://0.0.0.0:18080"]);
            await using var app = PuddingApplicationHost.Build(PuddingApplicationHost.CreateBuilder([], options));
            using var first = app.Services.CreateScope();
            using var second = app.Services.CreateScope();
            var owner = new MfaAccount("alice", 42, 1);
            var challenges = first.ServiceProvider.GetRequiredService<MfaChallengeStore<PasswordChallenge>>();
            var id = challenges.Issue("local", new(owner, "test"));
            var next = second.ServiceProvider.GetRequiredService<MfaChallengeStore<PasswordChallenge>>();
            Assert.Equal(owner, next.Take(id, "local")?.Account);
            Assert.Null(challenges.Take(id, "local"));
            var store = first.ServiceProvider.GetRequiredService<UserMfaStore>();
            Assert.NotNull(store.Begin(owner));
            Assert.True(File.Exists(Path.Combine(root.FullName, "auth", "mfa", "alice.json")));
            Assert.Same(store, second.ServiceProvider.GetRequiredService<UserMfaStore>());
            Assert.Same(first.ServiceProvider.GetRequiredService<LoginBruteForceGuard>(),
                second.ServiceProvider.GetRequiredService<LoginBruteForceGuard>());
            Assert.Same(first.ServiceProvider.GetRequiredService<PasskeyService>(),
                second.ServiceProvider.GetRequiredService<PasskeyService>());
        }
        finally
        {
            Serilog.Log.CloseAndFlush();
            root.Delete(true);
        }
    }

    [Fact]
    public async Task DesktopChild_CompositionRoot_ResolvesSingletonRuntimeToolsAndServices()
    {
        var dataRoot = Path.Combine(
            Path.GetTempPath(),
            "PuddingAgent",
            $"host-composition-{Guid.NewGuid():N}");

        try
        {
            var options = PuddingHostOptionsFactory.ForDesktopChild(
            [
                "--desktop-child",
                "--desktop-parent-pid", Environment.ProcessId.ToString(),
                "--data-root", dataRoot,
                "--urls", "http://0.0.0.0:18080",
            ]);

            var builder = PuddingApplicationHost.CreateBuilder([], options);
            // The product entry assembly declares this MVC part via the Web SDK. The xUnit entry point does not.
            builder.Services.AddControllers().AddApplicationPart(typeof(PuddingController.Controllers.SessionController).Assembly);
            await using var app = PuddingApplicationHost.Build(builder);
            // Test the actual product registration, independently of the isolated ACL test server.
            Assert.IsType<WorkspaceAuthorizationResultHandler>(app.Services.GetRequiredService<IAuthorizationMiddlewareResultHandler>());
            var mvc = app.Services.GetRequiredService<IOptions<MvcOptions>>().Value;
            Assert.Single(mvc.Filters.OfType<TypeFilterAttribute>(), f =>
                f.ImplementationType == typeof(WorkspaceRouteAuthorizationFilter) && f.Order < -2000);
            var actions = app.Services.GetRequiredService<IActionDescriptorCollectionProvider>()
                .ActionDescriptors.Items.OfType<ControllerActionDescriptor>().ToList();
            Assert.Contains(actions, a => a.ControllerTypeInfo.AsType() == typeof(WorkspaceApiController));
            var raw = actions.Where(a => a.ControllerTypeInfo.AsType() == typeof(PuddingRuntime.Controllers.RuntimeSessionController)
                || a.ControllerTypeInfo.AsType() == typeof(PuddingController.Controllers.WorkspaceController)
                || a.ControllerTypeInfo.AsType() == typeof(PuddingController.Controllers.SessionController)).ToList();
            var workspaceList = Assert.Single(raw, a => a.ControllerTypeInfo.AsType() == typeof(PuddingController.Controllers.SessionController)
                && a.ActionName == nameof(PuddingController.Controllers.SessionController.ListByWorkspace));
            Assert.NotEmpty(workspaceList.EndpointMetadata.OfType<IAuthorizeData>());
            Assert.DoesNotContain(workspaceList.EndpointMetadata.OfType<IAuthorizeData>(), a => a.Roles == "admin");
            Assert.All(raw.Except([workspaceList]), action => Assert.Contains(action.EndpointMetadata.OfType<IAuthorizeData>(), a => a.Roles == "admin"));

            var environment = app.Services.GetRequiredService<StartupEnvironmentInfo>();
            Assert.Equal(dataRoot, environment.DataDirectory);
            Assert.Single(app.Services.GetServices<IAgentLoopHook>().OfType<HarnessTelemetryHook>());
            Assert.Single(app.Services.GetServices<IAgentLoopHook>().OfType<RuntimeMeterHook>());
            Assert.Equal(Path.Combine(dataRoot, "config"), environment.ConfDirectory);
            Assert.IsType<PuddingHost.Services.StudioRuntimeBridgeFactory>(app.Services.GetRequiredService<
                PuddingAgentRuntimeBridge.IAgentRuntimeBridgeFactory<PuddingCode.Runtime.TurnExecutionContext>>());
            Assert.NotNull(app.Services.GetRequiredService<TurnExecutorAdapter>());
            Assert.Contains(app.Services.GetRequiredService<PuddingCode.Tools.IPuddingToolCatalogService>().ListTools(),
                tool => tool.ToolId == "manage_agents");
            Assert.IsType<PuddingPlatform.Services.Agents.TaskCrewAgentService>(
                app.Services.GetRequiredService<PuddingCode.Tasks.ITaskCrewAgentService>());
            Assert.IsType<PuddingWorkspaceIsolation.WorkspaceIsolationManager>(
                app.Services.GetRequiredService<PuddingWorkspaceIsolation.Contracts.IWorkspaceIsolationManager>());
            Assert.IsType<PuddingAgent.Services.DingTalkTurnExecutor>(app.Services.GetRequiredService<PuddingCode.Runtime.ITurnExecutor>());
            Assert.Single(app.Services.GetServices<IHostedService>().OfType<WorkspaceAutomationScheduleWorker>());
            Assert.False(app.Services.GetRequiredService<IOptions<HouseInspectionScheduleOptions>>().Value.Enabled);
            Assert.IsType<AudioTranscriptionService>(app.Services.GetRequiredService<PuddingCode.Abstractions.IAudioTranscriptionService>());
            Assert.IsType<VoiceSynthesisService>(app.Services.GetRequiredService<PuddingCode.Abstractions.IVoiceSynthesisService>());
            Assert.IsType<VoiceProviderFactory>(app.Services.GetRequiredService<PuddingCode.Abstractions.IVoiceProviderFactory>());
            Assert.IsType<RealtimeAudioTranscriptionService>(app.Services.GetRequiredService<RealtimeAudioTranscriptionService>());
            Assert.IsType<VoiceStreamTicketStore>(app.Services.GetRequiredService<VoiceStreamTicketStore>());

            Assert.Same(app.Services.GetRequiredService<WorkspaceAgentFileService>(),
                app.Services.GetRequiredService<PuddingAgentConfiguration.Contracts.IAgentConfigurationStore>());
            Assert.NotNull(app.Services.GetRequiredService<AgentConfigurationApiFactory>());

            Assert.NotNull(app.Services.GetRequiredService<PuddingAgent.Services.SlackConnectorFactory>());
            Assert.NotNull(app.Services.GetRequiredService<PuddingAgent.Tools.SlackLookupMemberTool>());
            var kernel = app.Services.GetServices<PuddingCode.Tools.IPuddingTool>().Select(t => t.Descriptor.ToolId).Order();
            Assert.Equal(new[] { "ask_user_question", "list_tool_approvals", "plugin_catalog", "plugin_diagnostics", "plugin_import",
                "plugin_load", "plugin_search", "plugin_uninstall", "plugin_unload", "request_tool_approval",
                "search_tools" }, kernel);
            var tools = app.Services.GetRequiredService<PuddingCode.Tools.IPuddingToolRegistry>();
            var ptc = app.Services.GetRequiredService<PuddingRuntime.Services.PtcReadOnlyBridge>();
            Assert.Same(ptc, app.Services.GetRequiredService<PuddingRuntime.Services.PtcReadOnlyBridge>());
            Assert.Same(app.Services.GetRequiredService<AskUserQuestionTool>(), tools.GetTool("ask_user_question"));
            Assert.Null(tools.GetTool("run_code"));
            Assert.Null(tools.GetTool("slack_lookup_member"));
            Assert.Null(tools.GetTool("shell"));
            var worker = new AgentInstanceManifest
            {
                AgentInstanceId = "crew.test.0", WorkspaceId = "ws", Lifecycle = "TaskBound", BoundTaskId = "card",
                Crew = new("coder", "builtin", ["src"], "digest", "user")
            };
            var crewContext = new PuddingCode.Tools.ToolExecutionContext
            {
                AgentInstanceId = worker.AgentInstanceId, WorkspaceId = "ws", SessionId = "task-session",
                CapabilityPolicy = PuddingHost.Services.BuiltInCrewTools.ForTurn(worker, "ws", worker.AgentInstanceId, null)
            };
            foreach (var id in new[] { "task_get", "task_claim", "task_comment", "task_update" })
                Assert.NotNull(tools.GetTool(id, crewContext));
            Assert.Null(tools.GetTool("task_comment", crewContext with { AgentInstanceId = "resident" }));
            Assert.Null(tools.GetTool("task_comment", crewContext with { CapabilityPolicy = null }));
            Assert.Null(tools.GetTool("shell", crewContext));

            Assert.IsType<FeishuRecipientDirectory>(
                app.Services.GetRequiredService<PuddingCode.Platform.IFeishuRecipientDirectory>());
            Assert.NotNull(app.Services.GetRequiredService<ListFeishuRecipientsTool>());

            var terminalPolicy = app.Services.GetRequiredService<ITerminalCommandPolicy>();
            var terminalAdmission = app.Services.GetRequiredService<PuddingCode.Abstractions.ITerminalCommandAdmission>();
            Assert.Same(terminalPolicy, terminalAdmission);
            Assert.Same(terminalPolicy, app.Services.GetRequiredService<DefaultTerminalCommandPolicy>());
            Assert.IsType<PuddingPlatform.Services.Goals.GoalCheckRunner>(
                app.Services.GetRequiredService<PuddingCode.Goals.IGoalCheckRunner>());
            var goalResume = app.Services.GetRequiredService<PuddingCode.Goals.IGoalResumeService>();
            Assert.Same(goalResume,
                app.Services.GetRequiredService<PuddingPlatform.Services.Goals.GoalResumeService>());
            Assert.Same(app.Services.GetRequiredService<GoalResumeTool>(),
                app.Services.GetRequiredService<GoalResumeTool>());
            using (var scope = app.Services.CreateScope())
            {
                Assert.Same(goalResume,
                    scope.ServiceProvider.GetRequiredService<PuddingCode.Goals.IGoalResumeService>());
                Assert.IsType<PuddingPlatform.Services.Goals.GoalRunStore>(
                    scope.ServiceProvider.GetRequiredService<PuddingPlatform.Services.Goals.GoalRunStore>());
            }
            terminalAdmission.EnsureAllowed("dotnet test --no-restore", isYoloMode: false);
            Assert.Throws<UnauthorizedAccessException>(() =>
                terminalAdmission.EnsureAllowed("taskkill /PID 1234", isYoloMode: false));

            var visionContext = app.Services.GetRequiredService<FrozenVisionContextAccessor>();
            Assert.Same(visionContext, app.Services.GetRequiredService<FrozenVisionContextAccessor>());
            // Optional constructor parameters can silently resolve to null even when
            // ValidateOnBuild succeeds. Check the actual product consumers as well.
            foreach (var consumer in new object[]
            {
                app.Services.GetRequiredService<AgentExecutionService>(),
                app.Services.GetRequiredService<IRuntimeLlmClient>(),
            })
            {
                var field = consumer.GetType().GetField("_frozenVisionContext",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                Assert.NotNull(field);
                Assert.Same(visionContext, field.GetValue(consumer));
            }

            // 前端改进 #1：presentation 投影器同样是 AgentExecutionService 的**可选**依赖，
            // 可选依赖可能在 ValidateOnBuild 通过时静默为 null，因此必须反射查真实消费者字段。
            var presentationField = typeof(AgentExecutionService).GetField(
                "_toolPresentationProjector",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert.NotNull(presentationField);
            Assert.Same(
                ToolPresentationProjector.Default,
                presentationField.GetValue(app.Services.GetRequiredService<AgentExecutionService>()));

            var compactionJournal = app.Services.GetRequiredService<PuddingRuntime.Services.Diagnostics.CompactionDiagnosticJournal>();
            var compactionField = typeof(AgentExecutionService).GetField("_compactionDiagnostics",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert.NotNull(compactionField);
            Assert.Same(compactionJournal, compactionField.GetValue(app.Services.GetRequiredService<AgentExecutionService>()));

            Assert.IsType<UserPreferenceService>(
                app.Services.GetRequiredService<IUserPreferenceService>());

            var taskCommandService = app.Services.GetRequiredService<ITaskAgentCommandService>();
            Assert.Same(
                taskCommandService,
                app.Services.GetRequiredService<ITaskAgentCommandService>());
            Assert.Same(
                app.Services.GetRequiredService<TaskListTool>(),
                app.Services.GetRequiredService<TaskListTool>());
            Assert.Same(
                app.Services.GetRequiredService<TaskGetTool>(),
                app.Services.GetRequiredService<TaskGetTool>());
            Assert.Same(
                app.Services.GetRequiredService<TaskClaimTool>(),
                app.Services.GetRequiredService<TaskClaimTool>());
            Assert.Same(
                app.Services.GetRequiredService<TaskUpdateTool>(),
                app.Services.GetRequiredService<TaskUpdateTool>());

            Assert.Single(
                app.Services.GetServices<IHostedService>()
                    .OfType<RetentionPruningService>());
        }
        finally
        {
            Serilog.Log.CloseAndFlush();
            if (Directory.Exists(dataRoot))
                Directory.Delete(dataRoot, recursive: true);
        }
    }
    /// <summary>
    /// RSI-G2：宿主必须**真的**把遥测 sink 注入到产品消费者里。
    /// <para>
    /// 只断言「接口能解析」不够：可选构造参数在 <c>ValidateOnBuild</c> 通过的情况下也可能静默为
    /// null（本文件既有注释已记录该失败模式），所以必须反射查<b>真实消费者的字段</b>。
    /// 并且断言 sink 绑定到<b>本宿主</b>的 data root，而不是某个硬编码路径。
    /// </para>
    /// </summary>
    [Fact]
    public async Task DesktopChild_CompositionRoot_InjectsSkillUsageTelemetrySinkIntoRealConsumer()
    {
        var dataRoot = Path.Combine(
            Path.GetTempPath(),
            "PuddingAgent",
            $"host-composition-telemetry-{Guid.NewGuid():N}");

        try
        {
            var options = PuddingHostOptionsFactory.ForDesktopChild(
            [
                "--desktop-child",
                "--desktop-parent-pid", Environment.ProcessId.ToString(),
                "--data-root", dataRoot,
                "--urls", "http://0.0.0.0:18082",
            ]);

            var builder = PuddingApplicationHost.CreateBuilder([], options);
            await using var app = PuddingApplicationHost.Build(builder);

            var expectedDirectory = PuddingDataPaths.FromRoot(dataRoot).SkillUsageTelemetryRoot;

            var sink = app.Services.GetRequiredService<ISkillUsageTelemetrySink>();
            Assert.IsType<JsonlSkillUsageTelemetrySink>(sink);

            // 1) 真实消费者字段必须指向同一个实例 —— 不是"接口恰好能解析"。
            var enforcer = app.Services.GetRequiredService<SkillEnforcerService>();
            var sinkField = typeof(SkillEnforcerService).GetField(
                "_telemetrySink",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert.NotNull(sinkField);
            Assert.Same(sink, sinkField.GetValue(enforcer));

            // 2) sink 必须绑定到本宿主的 data root（换 data root 就必须换落点）。
            var directoryField = typeof(JsonlSkillUsageTelemetrySink).GetField(
                "_directory",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert.NotNull(directoryField);
            Assert.Equal(expectedDirectory, directoryField.GetValue(sink) as string);

            // 3) 组合根不得在启动时创建遥测目录：缺目录是合法状态（尚无插桩），
            //    不得为了让目录存在而在启动期产生副作用。
            Assert.False(Directory.Exists(expectedDirectory));
        }
        finally
        {
            Serilog.Log.CloseAndFlush();
            if (Directory.Exists(dataRoot))
                Directory.Delete(dataRoot, recursive: true);
        }
    }
}

[CollectionDefinition("Pudding application host composition", DisableParallelization = true)]
public sealed class PuddingApplicationHostCompositionCollection;
