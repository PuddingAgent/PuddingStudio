using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PuddingBrowser.AgentTools;
using PuddingCode.Abstractions;
using PuddingCode.Runtime;
using PuddingCode.Tools;
using PuddingHost.Hosting;
using PuddingPlatform.Services.Tasks;
using PuddingRuntime.Services;
using PuddingRuntime.Services.Plugins;
using PuddingRuntime.Services.Tools;
using Xunit.Abstractions;

namespace PuddingHost.Tests.Hosting;

[Collection("Pudding application host composition")]
public sealed class ToolLocalityCatalogTests(ITestOutputHelper output)
{
    [Fact]
    public async Task EveryRegisteredAndConditionallyDeclaredToolHasExplicitLocality()
    {
        var root = Directory.CreateTempSubdirectory("pudding-locality-");
        try
        {
            var options = PuddingHostOptionsFactory.ForDesktopChild([
                "--desktop-child", "--desktop-parent-pid", Environment.ProcessId.ToString(),
                "--data-root", root.FullName, "--urls", "http://0.0.0.0:18080"]);
            await using var app = PuddingApplicationHost.Build(PuddingApplicationHost.CreateBuilder([], options));
            var catalog = app.Services.GetRequiredService<IPuddingToolCatalogService>().ListTools();
            Assert.Contains(catalog, t => t.ToolId == "file_read" && t.IsHostExport);
            Assert.Contains(catalog, t => t.ToolId == "plugin_import" && t.SourceKind == "BuiltIn");
            Assert.All(catalog, tool =>
                Assert.True(ToolExecutionLocalityMap.Resolve(tool).HasValue, tool.ToolId));

            // Also cover conditional registrations absent in this launch mode or package inventory.
            var assemblies = new[] { typeof(PuddingApplicationHost).Assembly, typeof(PuddingStudio.Api.StudioApiModule).Assembly,
                typeof(SearchToolsTool).Assembly,
                typeof(ListPanelsTool).Assembly, typeof(TaskCommentTool).Assembly };
            var declared = assemblies.SelectMany(a => a.GetTypes()).Select(t => t.GetCustomAttribute<ToolAttribute>())
                .OfType<ToolAttribute>().Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
            Assert.Contains("calendar_list", declared);
            Assert.All(declared, id => Assert.True(ToolExecutionLocalityMap.ForBuiltIn(id).HasValue, id));
            Assert.All(catalog.Where(t => declared.Contains(t.ToolId)), t =>
                Assert.Equal(ToolExecutionLocalityMap.ForBuiltIn(t.ToolId), ToolExecutionLocalityMap.Resolve(t)));
            output.WriteLine($"Catalog: {catalog.Count}, declared: {declared.Count}");
            foreach (var group in declared.GroupBy(ToolExecutionLocalityMap.ForBuiltIn))
                output.WriteLine($"{group.Key}: {group.Count()}");
            await VerifyMountedToolAsync(app.Services);
        }
        finally
        {
            Serilog.Log.CloseAndFlush();
            root.Delete(true);
        }
    }

    private static async Task VerifyMountedToolAsync(IServiceProvider services)
    {
        var registry = services.GetRequiredService<IPuddingToolRegistry>();
        var packages = services.GetRequiredService<HostToolContributions>();
        var context = new ToolExecutionContext
        {
            WorkspaceId = "test", AgentInstanceId = "agent", SessionId = "s",
            CapabilityPolicy = new() { AllowedToolNames = ["search_grep"] }
        };
        var mounted = registry.GetTool("search_grep", context);
        Assert.NotNull(mounted);
        Assert.True(mounted.Descriptor.IsHostExport);
        var router = new Mock<IRemoteToolRouter>(MockBehavior.Strict);
        router.Setup(r => r.TryExecuteAsync(mounted.Descriptor, It.IsAny<ToolExecutionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ToolExecutionResult.Fail("unsupported", status: "node.tool_unsupported"));
        var firewall = new Mock<IAgentFirewall>();
        var execution = new PuddingToolExecutionService(registry, new SandboxExecutor(NullLogger<SandboxExecutor>.Instance),
            NullLogger<PuddingToolExecutionService>.Instance, firewall: firewall.Object, remoteTools: router.Object);
        Task<ToolExecutionResult> Invoke() => execution.ExecuteAsync("search_grep", "{}", context, context.CapabilityPolicy);

        firewall.Setup(f => f.EvaluateAsync(It.IsAny<FirewallContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(FirewallDecision.Deny("denied", FirewallGate.Authorization));
        Assert.Equal(403, (await Invoke()).ExitCode);
        Assert.Empty(router.Invocations);
        firewall.Setup(f => f.EvaluateAsync(It.IsAny<FirewallContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(FirewallDecision.Allow());
        Assert.Equal("node.tool_unsupported", (await Invoke()).Status);
        Assert.Single(router.Invocations);

        // Simulate an unload while approval is pending. The stale export may no longer dispatch.
        var package = Assert.Single(packages.Packages(context), p => p.Active && p.Tools.Contains("search_grep"));
        var scope = ExecutablePluginService.Scope(context);
        var active = packages.Load(package.ContentHash, scope, "lookup", null, true, context);
        firewall.Setup(f => f.EvaluateAsync(It.IsAny<FirewallContext>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                await packages.UnloadAsync(active.ActivationId, scope, null, default);
                return FirewallDecision.Allow();
            });
        Assert.Equal("plugin.unloaded", (await Invoke()).Status);
        Assert.Single(router.Invocations);
    }
}
