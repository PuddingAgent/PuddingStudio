using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using PuddingCode.Observability;
using PuddingCode.Tools;
using PuddingRuntime.Services.Tools;

namespace PuddingRuntimeTests.Tools;

[TestClass]
[TestCategory("Component.PuddingRuntime")]
public sealed class AgentDiagnosticsHostMetricsTests
{
    [TestMethod]
    public async Task HostMetricsAction_ReturnsStructuredSnapshotAndSupportsEnvironmentAlias()
    {
        var stub = new StubHostMetricsService();
        var services = new ServiceCollection();
        using var provider = services.BuildServiceProvider();
        var tool = new AgentDiagnosticsTool(
            activitySink: null,
            scopeFactory: provider.GetRequiredService<IServiceScopeFactory>(),
            hostMetrics: stub);

        var result = await ExecuteAsync(tool, """{"action":"host_metrics","top_n":7,"sort_by":"cpu"}""");
        Assert.IsTrue(result.Success, result.Error);
        Assert.IsNotNull(stub.LastQuery);
        Assert.AreEqual(7, stub.LastQuery.TopN);
        Assert.AreEqual("cpu", stub.LastQuery.SortBy);

        using var doc = JsonDocument.Parse(result.Output);
        var root = doc.RootElement;
        Assert.IsTrue(root.GetProperty("cpu").GetProperty("available").GetBoolean());
        Assert.AreEqual(28.4, root.GetProperty("cpu").GetProperty("systemUsagePercent").GetDouble(), 1e-6);
        Assert.AreEqual(62.5, root.GetProperty("memory").GetProperty("usedPercent").GetDouble(), 1e-6);
        Assert.AreEqual(1, root.GetProperty("disks").GetProperty("drives").GetArrayLength());
        Assert.AreEqual(1, root.GetProperty("processes").GetProperty("topByCpu").GetArrayLength());

        // 兼容别名 environment
        var aliasResult = await ExecuteAsync(tool, """{"action":"environment","top_n":3}""");
        Assert.IsTrue(aliasResult.Success, aliasResult.Error);
        Assert.AreEqual(3, stub.LastQuery.TopN);
    }

    [TestMethod]
    public async Task HostMetricsAction_WhenServiceThrows_ReturnsGracefulJsonInsteadOfCrashing()
    {
        var services = new ServiceCollection();
        using var provider = services.BuildServiceProvider();
        var tool = new AgentDiagnosticsTool(
            activitySink: null,
            scopeFactory: provider.GetRequiredService<IServiceScopeFactory>(),
            hostMetrics: new ThrowingHostMetricsService());

        var result = await ExecuteAsync(tool, """{"action":"host_metrics"}""");
        Assert.IsTrue(result.Success, result.Error);

        using var doc = JsonDocument.Parse(result.Output);
        Assert.IsFalse(doc.RootElement.GetProperty("available").GetBoolean());
        StringAssert.Contains(doc.RootElement.GetProperty("error").GetString() ?? "", "Failed to collect");
    }

    private static Task<ToolExecutionResult> ExecuteAsync(AgentDiagnosticsTool tool, string argsJson)
    {
        return tool.ExecuteAsync(new ToolExecutionRequest
        {
            ToolCallId = "call-host-metrics",
            ArgumentsJson = argsJson,
            Context = new ToolExecutionContext
            {
                SessionId = "s1",
                WorkspaceId = "default",
                AgentInstanceId = "agent-1",
            },
        });
    }

    private sealed class StubHostMetricsService : IHostMetricsService
    {
        public HostMetricsQuery? LastQuery { get; private set; }

        public Task<HostMetricsSnapshot> CollectAsync(HostMetricsQuery? query = null, CancellationToken ct = default)
        {
            LastQuery = query;
            var item = new HostProcessItem
            {
                Pid = 1234,
                Name = "PuddingAgent",
                WorkingSetBytes = 256L * 1024 * 1024,
                CpuPercent = 4.2,
                TotalProcessorTimeSeconds = 12.5,
                StartedAtUtc = "2026-12-28T10:00:00Z",
                IsCurrentProcess = true,
            };

            return Task.FromResult(new HostMetricsSnapshot
            {
                CollectedAtUtc = "2026-12-28T12:00:00Z",
                Platform = new HostPlatformInfo
                {
                    OsDescription = "Microsoft Windows 11",
                    OsArchitecture = "X64",
                    ProcessArchitecture = "X64",
                    FrameworkDescription = ".NET 10.0",
                    LogicalProcessorCount = 16,
                    UptimeSeconds = 7200,
                },
                Cpu = new HostCpuMetrics
                {
                    Available = true,
                    SystemUsagePercent = 28.4,
                    ProcessUsagePercent = 4.2,
                    LogicalProcessorCount = 16,
                    Source = "windows-get-system-times",
                },
                Memory = new HostMemoryMetrics
                {
                    Available = true,
                    TotalBytes = 32L * 1024 * 1024 * 1024,
                    AvailableBytes = 12L * 1024 * 1024 * 1024,
                    UsedBytes = 20L * 1024 * 1024 * 1024,
                    UsedPercent = 62.5,
                    ProcessWorkingSetBytes = 256L * 1024 * 1024,
                    Source = "windows-global-memory-status",
                },
                Disks = new HostDiskMetrics
                {
                    Available = true,
                    Drives =
                    [
                        new HostDiskDriveInfo
                        {
                            Name = "C:\\",
                            DriveType = "Fixed",
                            DriveFormat = "NTFS",
                            TotalBytes = 500L * 1024 * 1024 * 1024,
                            FreeBytes = 150L * 1024 * 1024 * 1024,
                            UsedBytes = 350L * 1024 * 1024 * 1024,
                            UsedPercent = 70.0,
                            FreePercent = 30.0,
                            IsLowSpace = false,
                        },
                    ],
                    LowSpaceCount = 0,
                    LowPercentThreshold = 10.0,
                    LowFreeBytesThreshold = 5L * 1024 * 1024 * 1024,
                },
                Processes = new HostProcessMetrics
                {
                    Available = true,
                    TotalProcessCount = 120,
                    SampledProcessCount = 120,
                    TopN = query?.TopN ?? 10,
                    SortBy = query?.SortBy ?? "memory",
                    CurrentProcessId = 1234,
                    TopProcesses = [item],
                    TopByMemory = [item],
                    TopByCpu = [item],
                },
            });
        }
    }

    private sealed class ThrowingHostMetricsService : IHostMetricsService
    {
        public Task<HostMetricsSnapshot> CollectAsync(HostMetricsQuery? query = null, CancellationToken ct = default)
            => throw new InvalidOperationException("probe boom");
    }
}
