using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingCode.Observability;
using PuddingPlatform.Controllers.Api;

namespace PuddingPlatformTests.Controllers;

[TestClass]
[TestCategory("Component.PuddingPlatform")]
public sealed class RuntimeDiagnosticsControllerTests
{
    [TestMethod]
    public void GetHostMetrics_IsProtectedByAuthorizeAdminAndRoute()
    {
        var method = typeof(RuntimeDiagnosticsController).GetMethod(nameof(RuntimeDiagnosticsController.GetHostMetrics));
        Assert.IsNotNull(method);

        var authorize = method.GetCustomAttribute<AuthorizeAttribute>();
        Assert.IsNotNull(authorize);
        Assert.AreEqual("admin", authorize.Roles);

        var httpGet = method.GetCustomAttribute<HttpGetAttribute>();
        Assert.IsNotNull(httpGet);
        Assert.AreEqual("host-metrics", httpGet.Template);
    }

    [TestMethod]
    public async Task GetHostMetrics_AdminUser_ClampsParametersAndReturnsSnapshot()
    {
        var fakeMetrics = new FakeHostMetricsService();
        var controller = CreateController(fakeMetrics, isAdmin: true);

        var actionResult = await controller.GetHostMetrics(topN: 999, sortBy: "CPU", CancellationToken.None);

        var ok = Assert.IsInstanceOfType<OkObjectResult>(actionResult.Result);
        var snapshot = Assert.IsInstanceOfType<HostMetricsSnapshot>(ok.Value);
        Assert.IsNotNull(fakeMetrics.LastQuery);
        Assert.AreEqual(HostMetricsQuery.MaxTopN, fakeMetrics.LastQuery.TopN);
        Assert.AreEqual("cpu", fakeMetrics.LastQuery.SortBy);
        Assert.AreEqual("FakeOS", snapshot.Platform.OsDescription);
    }

    [TestMethod]
    public async Task GetHostMetrics_NonAdminUser_IsDenied()
    {
        var fakeMetrics = new FakeHostMetricsService();
        var controller = CreateController(fakeMetrics, isAdmin: false);

        var actionResult = await controller.GetHostMetrics(topN: 10, sortBy: "memory", CancellationToken.None);

        Assert.IsNull(fakeMetrics.LastQuery, "Non-admin requests must be rejected before collecting host metrics.");
        Assert.IsInstanceOfType<ObjectResult>(actionResult.Result);
        var objectResult = (ObjectResult)actionResult.Result!;
        Assert.AreEqual(StatusCodes.Status403Forbidden, objectResult.StatusCode);
    }

    [TestMethod]
    public async Task GetHostMetrics_WhenDegraded_ReturnsOkWithUnavailableMetadata()
    {
        var degraded = new FakeHostMetricsService(cpuAvailable: false);
        var controller = CreateController(degraded, isAdmin: true);

        var actionResult = await controller.GetHostMetrics(topN: 5, sortBy: "invalid", CancellationToken.None);

        var ok = Assert.IsInstanceOfType<OkObjectResult>(actionResult.Result);
        var snapshot = Assert.IsInstanceOfType<HostMetricsSnapshot>(ok.Value);
        Assert.IsFalse(snapshot.Cpu.Available);
        Assert.AreEqual("memory", degraded.LastQuery!.SortBy);
    }

    private static RuntimeDiagnosticsController CreateController(IHostMetricsService hostMetrics, bool isAdmin)
    {
        var controller = new RuntimeDiagnosticsController(
            new EmptyActivitySink(),
            hostMetrics,
            NullLogger<RuntimeDiagnosticsController>.Instance);

        var claims = new List<Claim> { new(ClaimTypes.Name, isAdmin ? "admin" : "viewer") };
        if (isAdmin)
        {
            claims.Add(new Claim(ClaimTypes.Role, "admin"));
        }

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth")),
            },
        };

        return controller;
    }

    private sealed class EmptyActivitySink : IRuntimeActivitySink
    {
        public Task RecordAsync(RuntimeActivity activity, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<RuntimeActivity>> QueryAsync(RuntimeActivityQuery query, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<RuntimeActivity>>([]);
    }

    private sealed class FakeHostMetricsService(bool cpuAvailable = true) : IHostMetricsService
    {
        public HostMetricsQuery? LastQuery { get; private set; }

        public Task<HostMetricsSnapshot> CollectAsync(HostMetricsQuery? query = null, CancellationToken ct = default)
        {
            LastQuery = query;
            return Task.FromResult(new HostMetricsSnapshot
            {
                CollectedAtUtc = "2026-12-28T12:00:00Z",
                Platform = new HostPlatformInfo
                {
                    OsDescription = "FakeOS",
                    OsArchitecture = "X64",
                    ProcessArchitecture = "X64",
                    FrameworkDescription = ".NET 10.0",
                    LogicalProcessorCount = 8,
                    UptimeSeconds = 1234,
                },
                Cpu = new HostCpuMetrics
                {
                    Available = cpuAvailable,
                    SystemUsagePercent = cpuAvailable ? 33.3 : null,
                    ProcessUsagePercent = 2.1,
                    LogicalProcessorCount = 8,
                    Source = cpuAvailable ? "windows-get-system-times" : "unavailable",
                    UnavailableReason = cpuAvailable ? null : "probe unavailable",
                },
                Memory = new HostMemoryMetrics
                {
                    Available = true,
                    TotalBytes = 16L * 1024 * 1024 * 1024,
                    AvailableBytes = 8L * 1024 * 1024 * 1024,
                    UsedBytes = 8L * 1024 * 1024 * 1024,
                    UsedPercent = 50.0,
                    ProcessWorkingSetBytes = 100L * 1024 * 1024,
                    Source = "windows-global-memory-status",
                },
                Disks = new HostDiskMetrics
                {
                    Available = true,
                    Drives = [],
                    LowSpaceCount = 0,
                    LowPercentThreshold = 10.0,
                    LowFreeBytesThreshold = 5L * 1024 * 1024 * 1024,
                },
                Processes = new HostProcessMetrics
                {
                    Available = true,
                    TotalProcessCount = 0,
                    SampledProcessCount = 0,
                    TopN = query?.TopN ?? 10,
                    SortBy = query?.SortBy ?? "memory",
                    CurrentProcessId = 1,
                    TopProcesses = [],
                    TopByMemory = [],
                    TopByCpu = [],
                },
            });
        }
    }
}
