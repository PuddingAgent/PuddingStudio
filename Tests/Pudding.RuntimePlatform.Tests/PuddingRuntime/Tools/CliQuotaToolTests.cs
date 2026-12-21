using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using PuddingCliQuota;
using PuddingCode.Tools;
using PuddingRuntime.Services.Tools;

namespace PuddingRuntimeTests.Tools;

/// <summary>
/// <c>cli_quota</c> 内建工具契约测试：自动发现、成功回执（含 disabled）、强制刷新透传、失败不伪造。
/// </summary>
[TestClass]
[TestCategory("Component.PuddingRuntime")]
public sealed class CliQuotaToolTests
{
    private sealed class StubCliQuotaService(
        Func<string, bool, CancellationToken, Task<CliQuotaSnapshot>> handler) : ICliQuotaService
    {
        public string? LastTool { get; private set; }
        public bool LastForceRefresh { get; private set; }

        public Task<CliQuotaSnapshot> GetQuotaAsync(
            string tool = "agy",
            bool forceRefresh = false,
            CancellationToken ct = default)
        {
            LastTool = tool;
            LastForceRefresh = forceRefresh;
            return handler(tool, forceRefresh, ct);
        }

        public async Task<IReadOnlyList<CliQuotaSnapshot>> ListQuotasAsync(
            bool forceRefresh = false,
            CancellationToken ct = default) =>
            [await GetQuotaAsync("agy", forceRefresh, ct)];

        public CliQuotaSnapshot? TryGetCachedQuota(string tool = "agy") => null;

        public void InvalidateCache(string? tool = null) { }
    }

    private static Task<ToolExecutionResult> ExecuteAsync(CliQuotaTool tool, string argsJson) =>
        tool.ExecuteAsync(new ToolExecutionRequest
        {
            ToolCallId = "call-cli-quota",
            ArgumentsJson = argsJson,
            Context = new ToolExecutionContext
            {
                SessionId = "s-1",
                WorkspaceId = "default",
                AgentInstanceId = "a-1",
            },
        });

    [TestMethod]
    public void Tool_IsDiscoverableByAttribute_AndActivatesFromToolRegistry()
    {
        var attrs = typeof(CliQuotaTool).GetCustomAttributes(typeof(ToolAttribute), inherit: false);
        Assert.HasCount(1, attrs, "cli_quota 需要 [Tool] 特性才会被 AddPuddingToolsFromAssembly 自动发现。");

        var services = new ServiceCollection();
        services.AddPuddingToolRegistry();
        services.AddPuddingToolsFromAssembly(typeof(CliQuotaTool).Assembly);
        using var sp = services.BuildServiceProvider();

        var quotaService = sp.GetService<ICliQuotaService>();
        Assert.IsNotNull(quotaService, "AddPuddingToolRegistry 必须默认注册 ICliQuotaService，确保 CliQuotaTool 可激活。");
    }

    [TestMethod]
    public async Task Execute_Success_ReturnsStructuredGroupsIncludingDisabled()
    {
        var snapshot = new CliQuotaSnapshot(
            Tool: "agy",
            Driver: "antigravity",
            IsAvailable: true,
            Groups:
            [
                new CliQuotaModelGroup("Gemini Models",
                [
                    new CliQuotaLimitEntry("Weekly Limit Remaining", "weekly", 11, false, DateTimeOffset.Parse("2026-12-21T06:03:56Z")),
                    new CliQuotaLimitEntry("Five Hour Limit Remaining", "five_hour", 22, false, DateTimeOffset.Parse("2026-12-19T06:50:33Z")),
                ]),
                new CliQuotaModelGroup("Claude and GPT models",
                [
                    new CliQuotaLimitEntry("Weekly Limit Remaining", "weekly", 0, false, DateTimeOffset.Parse("2026-12-24T13:47:59Z")),
                    new CliQuotaLimitEntry("Five Hour Limit Remaining", "five_hour", null, true, null),
                ]),
            ],
            QueriedAtUtc: DateTimeOffset.Parse("2026-12-19T05:00:00Z"),
            CacheExpiresAtUtc: DateTimeOffset.Parse("2026-12-19T05:03:00Z"),
            FromCache: false,
            Error: null,
            ErrorCode: null);

        var stub = new StubCliQuotaService((_, _, _) => Task.FromResult(snapshot));
        var tool = new CliQuotaTool(stub);

        var result = await ExecuteAsync(tool, """{"refresh":true}""");

        Assert.IsTrue(result.Success, result.Error);
        Assert.AreEqual("agy", stub.LastTool);
        Assert.IsTrue(stub.LastForceRefresh);

        using var doc = JsonDocument.Parse(result.Output!);
        Assert.AreEqual("agy", doc.RootElement.GetProperty("tool").GetString());
        Assert.IsTrue(doc.RootElement.GetProperty("isAvailable").GetBoolean());
        var groups = doc.RootElement.GetProperty("groups");
        Assert.AreEqual(2, groups.GetArrayLength());

        var claudeFiveHour = groups[1].GetProperty("limits")[1];
        Assert.IsTrue(claudeFiveHour.GetProperty("isDisabled").GetBoolean());
        Assert.AreEqual(JsonValueKind.Null, claudeFiveHour.GetProperty("remainingPercent").ValueKind);
    }

    private sealed class LoggedOutAgy : ICliExecutableLocator, ICliUsageCommandRunner
    {
        public string FindExecutable(string toolOrDriver) => "agy";

        public Task<CliProcessResult> RunAsync(string executablePath, IReadOnlyList<string> arguments,
            TimeSpan timeout, CancellationToken ct = default) =>
            Task.FromResult(new CliProcessResult(1, "", "Not logged in. Run agy login.", false));
    }

    [TestMethod]
    public async Task Execute_LoggedOutAgy_ReportsLoginErrorWithoutQuota()
    {
        var agy = new LoggedOutAgy();
        using var service = new CliQuotaService(agy, agy);

        var result = await ExecuteAsync(new CliQuotaTool(service), "{}");

        Assert.IsFalse(result.Success);
        StringAssert.Contains(result.Error, "Not logged in");
        Assert.IsEmpty(result.Output);
    }

    [TestMethod]
    public async Task Execute_Unavailable_FailsWithoutFabricating()
    {
        var failedSnapshot = new CliQuotaSnapshot(
            Tool: "agy",
            Driver: "antigravity",
            IsAvailable: false,
            Groups: [],
            QueriedAtUtc: DateTimeOffset.UtcNow,
            CacheExpiresAtUtc: null,
            FromCache: false,
            Error: "查询 agy 额度超时（超过 30 秒），请稍后重试。",
            ErrorCode: "timeout");

        var stub = new StubCliQuotaService((_, _, _) => Task.FromResult(failedSnapshot));
        var tool = new CliQuotaTool(stub);

        var result = await ExecuteAsync(tool, """{}""");

        Assert.IsFalse(result.Success);
        StringAssert.Contains(result.Error, "超时");
    }
}
