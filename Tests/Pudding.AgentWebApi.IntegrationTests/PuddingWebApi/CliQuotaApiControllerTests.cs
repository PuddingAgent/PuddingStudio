using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PuddingCliQuota;
using PuddingCode.Runtime;
using PuddingPlatform.Data.Dtos;
using PuddingPlatform.Services;

namespace PuddingWebApiTests;

/// <summary>
/// <c>GET /api/cli-quotas</c> 与 <c>GET /api/workspaces/{workspaceId}/agents</c> 额度摘要真宿主验收测试。
/// </summary>
[TestClass]
[TestCategory("Component.PuddingWebApi")]
[DoNotParallelize]
public sealed class CliQuotaApiControllerTests
{
    private const string SampleOutput =
        "Gemini Models\tWeekly Limit Remaining\t11%\t2026-12-21T06:03:56Z\n" +
        "Gemini Models\tFive Hour Limit Remaining\t22%\t2026-12-19T06:50:33Z\n" +
        "Claude and GPT models\tWeekly Limit Remaining\t0%\t2026-12-24T13:47:59Z\n" +
        "Claude and GPT models\tFive Hour Limit Remaining\tdisabled\n";

    private sealed class StubLocator : ICliExecutableLocator
    {
        public string? FindExecutable(string toolOrDriver) =>
            CliQuotaService.IsAgyTool(toolOrDriver) ? @"C:\fake\agy.exe" : null;
    }

    private sealed class CountingRunner(Func<int, CliProcessResult> respond) : ICliUsageCommandRunner
    {
        public int Calls { get; private set; }

        public Task<CliProcessResult> RunAsync(
            string executablePath,
            IReadOnlyList<string> arguments,
            TimeSpan timeout,
            CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(respond(Calls));
        }
    }

    private sealed class WaitingRunner : ICliUsageCommandRunner
    {
        public readonly TaskCompletionSource<CliProcessResult> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<CliProcessResult> RunAsync(string executablePath, IReadOnlyList<string> arguments,
            TimeSpan timeout, CancellationToken ct = default) => Result.Task.WaitAsync(ct);
    }

    [TestMethod]
    public async Task SlowRefresh_SendsWhitespaceWhilePending_AndCompletesWithOneJsonObject()
    {
        var runner = new WaitingRunner();
        using var service = new CliQuotaService(new StubLocator(), runner);
        using var factory = new CustomWebApplicationFactory(services =>
        {
            services.RemoveAll<ICliQuotaService>();
            services.AddSingleton<ICliQuotaService>(service);
        });
        factory.RegisterWorkspaceTestAdmin();
        using var client = factory.CreateClient();
        JwtHelper.SetBearerToken(client);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        using var response = await client.GetAsync("/api/cli-quotas/agy?refresh=true",
            HttpCompletionOption.ResponseHeadersRead, timeout.Token).WaitAsync(TimeSpan.FromSeconds(8));
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("application/json", response.Content.Headers.ContentType?.MediaType);
        var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        var prefix = new byte[2];
        await stream.ReadExactlyAsync(prefix, timeout.Token);
        Assert.AreEqual("  ", System.Text.Encoding.UTF8.GetString(prefix));
        runner.Result.SetResult(new CliProcessResult(0, SampleOutput, "", false));
        using var json = JsonDocument.Parse("  " + await new StreamReader(stream).ReadToEndAsync(timeout.Token));
        Assert.IsTrue(json.RootElement.GetProperty("isAvailable").GetBoolean());
        Assert.AreEqual("agy", json.RootElement.GetProperty("tool").GetString());
    }

    private sealed class StubCliInstallations(IReadOnlyList<CliInstallationOption> items) : IWorkspaceCliInstallations
    {
        public IReadOnlyList<CliInstallationOption> List(string workspaceId, string actorId) => items;
        public Task<IReadOnlyDictionary<string, string>> ListModelsAsync(string workspaceId, string actorId, string agentId, CancellationToken ct, bool refresh = false) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>());
        public Task<IReadOnlyDictionary<string, string>> ListModelsForSourceAsync(string workspaceId, string actorId, bool canEnableLocal, string? installationId, string? driver, CancellationToken ct, bool refresh = false) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>());
        public Task<IReadOnlyList<CliToolOption>> DiscoverAsync(string workspaceId, string actorId, bool canEnable, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<CliToolOption>>([]);
        public (string InstallationId, Action? Undo) EnableLocal(string workspaceId, string actorId, string driver) =>
            throw new NotSupportedException();
        public void Require(string workspaceId, string actorId, string installationId) { }
    }

    [TestMethod]
    public async Task GetCliQuotas_RequiresAuthorization()
    {
        using var factory = new CustomWebApplicationFactory();
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/api/cli-quotas");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task GetCliQuotas_ReturnsStructuredCamelCaseJson_CachesAndSupportsForceRefresh()
    {
        var runner = new CountingRunner(call =>
        {
            var pct = call == 1 ? 11 : 9;
            var stdout =
                $"Gemini Models\tWeekly Limit Remaining\t{pct}%\t2026-12-21T06:03:56Z\n" +
                "Gemini Models\tFive Hour Limit Remaining\t22%\t2026-12-19T06:50:33Z\n" +
                "Claude and GPT models\tWeekly Limit Remaining\t0%\t2026-12-24T13:47:59Z\n" +
                "Claude and GPT models\tFive Hour Limit Remaining\tdisabled\n";
            return new CliProcessResult(0, stdout, "", false);
        });

        using var quotaService = new CliQuotaService(new StubLocator(), runner);
        using var factory = new CustomWebApplicationFactory(services =>
        {
            services.RemoveAll<ICliQuotaService>();
            services.AddSingleton<ICliQuotaService>(quotaService);
        });
        factory.RegisterWorkspaceTestAdmin();
        using var client = factory.CreateClient();
        JwtHelper.SetBearerToken(client);

        // 首次查询 GET /api/cli-quotas
        var firstResp = await client.GetAsync("/api/cli-quotas");
        Assert.AreEqual(HttpStatusCode.OK, firstResp.StatusCode);
        var firstBody = await firstResp.Content.ReadAsStringAsync();
        using (var doc = JsonDocument.Parse(firstBody))
        {
            Assert.AreEqual(JsonValueKind.Array, doc.RootElement.ValueKind);
            Assert.AreEqual(1, doc.RootElement.GetArrayLength());
            var agy = doc.RootElement[0];
            Assert.AreEqual("agy", agy.GetProperty("tool").GetString());
            Assert.AreEqual("antigravity", agy.GetProperty("driver").GetString());
            Assert.IsTrue(agy.GetProperty("isAvailable").GetBoolean());
            Assert.IsFalse(agy.GetProperty("fromCache").GetBoolean());

            var groups = agy.GetProperty("groups");
            Assert.AreEqual(2, groups.GetArrayLength());
            Assert.AreEqual("Gemini Models", groups[0].GetProperty("groupName").GetString());
            Assert.AreEqual(11, groups[0].GetProperty("limits")[0].GetProperty("remainingPercent").GetInt32());

            var claudeFiveHour = groups[1].GetProperty("limits")[1];
            Assert.IsTrue(claudeFiveHour.GetProperty("isDisabled").GetBoolean());
            Assert.AreEqual(JsonValueKind.Null, claudeFiveHour.GetProperty("remainingPercent").ValueKind);
        }
        Assert.AreEqual(1, runner.Calls);

        // 再次查询命中缓存
        var cachedResp = await client.GetAsync("/api/cli-quotas/agy");
        Assert.AreEqual(HttpStatusCode.OK, cachedResp.StatusCode);
        using (var doc = JsonDocument.Parse(await cachedResp.Content.ReadAsStringAsync()))
        {
            Assert.IsTrue(doc.RootElement.GetProperty("fromCache").GetBoolean());
            Assert.AreEqual(11, doc.RootElement.GetProperty("groups")[0].GetProperty("limits")[0].GetProperty("remainingPercent").GetInt32());
        }
        Assert.AreEqual(1, runner.Calls);

        // ?refresh=true 绕过缓存重新执行
        var refreshResp = await client.GetAsync("/api/cli-quotas/agy?refresh=true");
        Assert.AreEqual(HttpStatusCode.OK, refreshResp.StatusCode);
        using (var doc = JsonDocument.Parse(await refreshResp.Content.ReadAsStringAsync()))
        {
            Assert.IsFalse(doc.RootElement.GetProperty("fromCache").GetBoolean());
            Assert.AreEqual(9, doc.RootElement.GetProperty("groups")[0].GetProperty("limits")[0].GetProperty("remainingPercent").GetInt32());
        }
        Assert.AreEqual(2, runner.Calls);

        // 不支持的工具不伪造
        var unsupportedResp = await client.GetAsync("/api/cli-quotas/codex");
        Assert.AreEqual(HttpStatusCode.OK, unsupportedResp.StatusCode);
        using (var doc = JsonDocument.Parse(await unsupportedResp.Content.ReadAsStringAsync()))
        {
            Assert.IsFalse(doc.RootElement.GetProperty("isAvailable").GetBoolean());
            Assert.AreEqual("unsupported_tool", doc.RootElement.GetProperty("errorCode").GetString());
            Assert.AreEqual(0, doc.RootElement.GetProperty("groups").GetArrayLength());
        }
        Assert.AreEqual(2, runner.Calls);
    }

    [TestMethod]
    public async Task AgentList_AttachesCachedAgyQuotaWithoutBlocking()
    {
        var runner = new CountingRunner(_ => new CliProcessResult(0, SampleOutput, "", false));
        using var quotaService = new CliQuotaService(new StubLocator(), runner);
        var stubInstallations = new StubCliInstallations(
        [
            new CliInstallationOption("inst-agy", "反重力", "antigravity", []),
            new CliInstallationOption("inst-codex", "Codex", "codex", []),
        ]);

        using var factory = new CustomWebApplicationFactory(services =>
        {
            services.RemoveAll<ICliQuotaService>();
            services.AddSingleton<ICliQuotaService>(quotaService);
            services.RemoveAll<IWorkspaceCliInstallations>();
            services.AddSingleton<IWorkspaceCliInstallations>(stubInstallations);
        });
        factory.RegisterWorkspaceTestAdmin();
        using var client = factory.CreateClient();
        JwtHelper.SetBearerToken(client);

        string agyAgentId;
        string codexAgentId;
        using (var scope = factory.Services.CreateScope())
        {
            var agentSvc = scope.ServiceProvider.GetRequiredService<WorkspaceAgentFileService>();
            var createdAgy = await agentSvc.CreateAgentAsync(
                "default",
                new CreateWorkspaceAgentRequest("Agy Agent", "desc", "反重力助手", null, null, null, null, null, null, CliInstallationId: "inst-agy"),
                CancellationToken.None,
                "admin",
                true);
            var createdCodex = await agentSvc.CreateAgentAsync(
                "default",
                new CreateWorkspaceAgentRequest("Codex Agent", "desc", "Codex助手", null, null, null, null, null, null, CliInstallationId: "inst-codex"),
                CancellationToken.None,
                "admin",
                true);
            agyAgentId = createdAgy.AgentId;
            codexAgentId = createdCodex.AgentId;
        }

        // 冷缓存时：agent list 不阻塞、不启动 agy usage，quota 为 null
        var coldResp = await client.GetAsync("/api/workspaces/default/agents");
        Assert.AreEqual(HttpStatusCode.OK, coldResp.StatusCode);
        Assert.AreEqual(0, runner.Calls, "agent list 绝不能阻塞启动 agy usage 子进程");
        using (var doc = JsonDocument.Parse(await coldResp.Content.ReadAsStringAsync()))
        {
            var agyAgent = doc.RootElement.EnumerateArray()
                .First(a => a.GetProperty("agentId").GetString() == agyAgentId);
            Assert.IsTrue(
                !agyAgent.TryGetProperty("quota", out var q) || q.ValueKind == JsonValueKind.Null,
                "冷缓存时 agy agent 的 quota 应为 null，绝不能伪造");
        }

        // 预热缓存后：agent list 立即带出 agy 额度摘要，且不触发新的子进程
        var warmResp = await client.GetAsync("/api/cli-quotas/agy");
        Assert.AreEqual(HttpStatusCode.OK, warmResp.StatusCode);
        Assert.AreEqual(1, runner.Calls);

        var listResp = await client.GetAsync("/api/workspaces/default/agents");
        Assert.AreEqual(HttpStatusCode.OK, listResp.StatusCode);
        Assert.AreEqual(1, runner.Calls, "命中缓存后 agent list 不得重复执行 agy usage");

        using (var doc = JsonDocument.Parse(await listResp.Content.ReadAsStringAsync()))
        {
            var agyAgent = doc.RootElement.EnumerateArray()
                .First(a => a.GetProperty("agentId").GetString() == agyAgentId);
            var quota = agyAgent.GetProperty("quota");
            Assert.AreEqual("cli_quota", quota.GetProperty("kind").GetString());
            Assert.AreEqual("agy", quota.GetProperty("source").GetString());
            Assert.IsTrue(quota.GetProperty("isAvailable").GetBoolean());
            Assert.AreEqual(2, quota.GetProperty("groups").GetArrayLength());

            var codexAgent = doc.RootElement.EnumerateArray()
                .First(a => a.GetProperty("agentId").GetString() == codexAgentId);
            Assert.IsTrue(
                !codexAgent.TryGetProperty("quota", out var cq) || cq.ValueKind == JsonValueKind.Null,
                "本期只做 agy，codex agent 不应附带 agy 额度");
        }
    }
}
