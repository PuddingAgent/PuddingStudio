using PuddingCliQuota;

namespace PuddingCliQuotaTests;

[TestClass]
[TestCategory("Component.PuddingCliQuota")]
[TestCategory("Domain.Foundation")]
public sealed class CliQuotaServiceTests
{
    private sealed class StubLocator(string? executable) : ICliExecutableLocator
    {
        public string? FindExecutable(string toolOrDriver) =>
            CliQuotaService.IsAgyTool(toolOrDriver) ? executable : null;
    }

    private sealed class StubRunner(
        Func<string, IReadOnlyList<string>, TimeSpan, CancellationToken, Task<CliProcessResult>> handler)
        : ICliUsageCommandRunner
    {
        public int CallCount { get; private set; }
        public string? LastExecutable { get; private set; }
        public IReadOnlyList<string>? LastArguments { get; private set; }

        public Task<CliProcessResult> RunAsync(
            string executablePath,
            IReadOnlyList<string> arguments,
            TimeSpan timeout,
            CancellationToken ct = default)
        {
            CallCount++;
            LastExecutable = executablePath;
            LastArguments = arguments;
            return handler(executablePath, arguments, timeout, ct);
        }
    }

    private sealed class ManualTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtc;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }

    [TestMethod]
    public async Task GetQuotaAsync_Success_ParsesCachesAndServesNonBlockingCache()
    {
        var time = new ManualTimeProvider(DateTimeOffset.Parse("2026-12-19T12:00:00Z"));
        var runner = new StubRunner((_, _, _, _) => Task.FromResult(
            new CliProcessResult(0, AgyUsageParserTests.SampleAgyOutput, "", false)));
        using var service = new CliQuotaService(
            new StubLocator(@"C:\Users\test\AppData\Local\agy\bin\agy.exe"),
            runner,
            new CliQuotaOptions(cacheTtl: TimeSpan.FromSeconds(120)),
            time);

        Assert.IsNull(service.TryGetCachedQuota("agy"), "冷启动前缓存必须为空");

        var first = await service.GetQuotaAsync("agy");
        Assert.IsTrue(first.IsAvailable);
        Assert.IsFalse(first.FromCache);
        Assert.AreEqual("agy", first.Tool);
        Assert.AreEqual("antigravity", first.Driver);
        Assert.HasCount(2, first.Groups);
        Assert.AreEqual(1, runner.CallCount);
        CollectionAssert.AreEqual(new[] { "usage" }, runner.LastArguments!.ToArray());

        // 同步非阻塞缓存读取命中
        var cachedNonBlocking = service.TryGetCachedQuota("antigravity");
        Assert.IsNotNull(cachedNonBlocking);
        Assert.IsTrue(cachedNonBlocking.FromCache);
        Assert.AreEqual(11, cachedNonBlocking.Groups[0].Limits[0].RemainingPercent);
        Assert.AreEqual(1, runner.CallCount);

        // TTL 内再次查询走缓存
        time.Advance(TimeSpan.FromSeconds(119));
        var second = await service.GetQuotaAsync("antigravity");
        Assert.IsTrue(second.IsAvailable);
        Assert.IsTrue(second.FromCache);
        Assert.AreEqual(1, runner.CallCount);

        // 超过 TTL 后缓存过期，TryGetCachedQuota 返回 null，GetQuotaAsync 重新触发子进程
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.IsNull(service.TryGetCachedQuota("agy"), "超过 TTL 后非阻塞缓存必须失效");

        var third = await service.GetQuotaAsync("agy");
        Assert.IsTrue(third.IsAvailable);
        Assert.IsFalse(third.FromCache);
        Assert.AreEqual(2, runner.CallCount);
    }

    [TestMethod]
    public async Task GetQuotaAsync_ForceRefresh_BypassesValidCache()
    {
        var time = new ManualTimeProvider(DateTimeOffset.Parse("2026-12-19T12:00:00Z"));
        var percent = 40;
        var runner = new StubRunner((_, _, _, _) =>
        {
            var stdout = $"Gemini Models\tWeekly Limit Remaining\t{percent}%\t2026-12-21T06:03:56Z\n";
            percent -= 5;
            return Task.FromResult(new CliProcessResult(0, stdout, "", false));
        });
        using var service = new CliQuotaService(
            new StubLocator(@"C:\agy\agy.exe"),
            runner,
            new CliQuotaOptions(cacheTtl: TimeSpan.FromSeconds(180)),
            time);

        var first = await service.GetQuotaAsync("agy");
        Assert.AreEqual(40, first.Groups[0].Limits[0].RemainingPercent);

        var refreshed = await service.GetQuotaAsync("agy", forceRefresh: true);
        Assert.IsFalse(refreshed.FromCache);
        Assert.AreEqual(35, refreshed.Groups[0].Limits[0].RemainingPercent);
        Assert.AreEqual(2, runner.CallCount);
    }

    [TestMethod]
    public async Task GetQuotaAsync_Timeout_ReturnsUnavailableWithoutFabricatingOrCaching()
    {
        var runner = new StubRunner((_, _, _, _) => Task.FromResult(
            new CliProcessResult(-1, "", "", TimedOut: true)));
        using var service = new CliQuotaService(
            new StubLocator(@"C:\agy\agy.exe"),
            runner,
            new CliQuotaOptions(commandTimeout: TimeSpan.FromSeconds(20)));

        var snapshot = await service.GetQuotaAsync("agy");

        Assert.IsFalse(snapshot.IsAvailable);
        Assert.AreEqual("timeout", snapshot.ErrorCode);
        Assert.HasCount(0, snapshot.Groups);
        Assert.IsNull(snapshot.CacheExpiresAtUtc);
        Assert.IsNull(service.TryGetCachedQuota("agy"), "超时结果绝不能缓存为可用数据");
    }

    [TestMethod]
    public async Task GetQuotaAsync_NonZeroExitCode_ReturnsUnavailableWithoutFabricatingOrCaching()
    {
        var runner = new StubRunner((_, _, _, _) => Task.FromResult(
            new CliProcessResult(2, "", "auth token expired\nplease login", TimedOut: false)));
        using var service = new CliQuotaService(new StubLocator(@"C:\agy\agy.exe"), runner);

        var snapshot = await service.GetQuotaAsync("agy");

        Assert.IsFalse(snapshot.IsAvailable);
        Assert.AreEqual("exit_nonzero", snapshot.ErrorCode);
        Assert.HasCount(0, snapshot.Groups);
        Assert.Contains("退出码 2", snapshot.Error!);
        Assert.Contains("auth token expired", snapshot.Error!);
        Assert.IsNull(service.TryGetCachedQuota("agy"));
    }

    [TestMethod]
    public async Task GetQuotaAsync_MissingExecutable_ReturnsNotInstalledWithoutRunningProcess()
    {
        var runner = new StubRunner((_, _, _, _) => throw new AssertFailedException("未安装时不应启动子进程"));
        using var service = new CliQuotaService(new StubLocator(null), runner);

        var snapshot = await service.GetQuotaAsync("agy");

        Assert.IsFalse(snapshot.IsAvailable);
        Assert.AreEqual("not_installed", snapshot.ErrorCode);
        Assert.HasCount(0, snapshot.Groups);
        Assert.AreEqual(0, runner.CallCount);
    }

    [TestMethod]
    public async Task GetQuotaAsync_MalformedStdout_ReturnsParseErrorWithoutCaching()
    {
        var runner = new StubRunner((_, _, _, _) => Task.FromResult(
            new CliProcessResult(0, "unexpected error text", "", TimedOut: false)));
        using var service = new CliQuotaService(new StubLocator(@"C:\agy\agy.exe"), runner);

        var snapshot = await service.GetQuotaAsync("agy");

        Assert.IsFalse(snapshot.IsAvailable);
        Assert.AreEqual("parse_error", snapshot.ErrorCode);
        Assert.HasCount(0, snapshot.Groups);
        Assert.IsNull(service.TryGetCachedQuota("agy"));
    }

    [TestMethod]
    public async Task GetQuotaAsync_UnsupportedTool_ReturnsUnsupportedWithoutRunningProcess()
    {
        var runner = new StubRunner((_, _, _, _) => throw new AssertFailedException("不支持的工具不应启动子进程"));
        using var service = new CliQuotaService(new StubLocator(@"C:\agy\agy.exe"), runner);

        var snapshot = await service.GetQuotaAsync("codex");

        Assert.IsFalse(snapshot.IsAvailable);
        Assert.AreEqual("unsupported_tool", snapshot.ErrorCode);
        Assert.HasCount(0, snapshot.Groups);
        Assert.AreEqual(0, runner.CallCount);
    }

    [TestMethod]
    public async Task GetQuotaAsync_ForceRefreshFailure_ClearsStaleCache()
    {
        var succeed = true;
        var runner = new StubRunner((_, _, _, _) => Task.FromResult(
            succeed
                ? new CliProcessResult(0, AgyUsageParserTests.SampleAgyOutput, "", false)
                : new CliProcessResult(1, "", "network down", false)));
        using var service = new CliQuotaService(new StubLocator(@"C:\agy\agy.exe"), runner);

        var ok = await service.GetQuotaAsync("agy");
        Assert.IsTrue(ok.IsAvailable);
        Assert.IsNotNull(service.TryGetCachedQuota("agy"));

        succeed = false;
        var failed = await service.GetQuotaAsync("agy", forceRefresh: true);
        Assert.IsFalse(failed.IsAvailable);
        Assert.HasCount(0, failed.Groups);
        Assert.IsNull(service.TryGetCachedQuota("agy"), "强制刷新失败时不应保留过时缓存误导调用方");
    }

    [TestMethod]
    public async Task GetQuotaAsync_ConcurrentColdCalls_CoalesceToSingleSubprocess()
    {
        var gate = new TaskCompletionSource<CliProcessResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new StubRunner((_, _, _, _) => gate.Task);
        using var service = new CliQuotaService(new StubLocator(@"C:\agy\agy.exe"), runner);

        var t1 = service.GetQuotaAsync("agy");
        var t2 = service.GetQuotaAsync("agy");
        var t3 = service.GetQuotaAsync("antigravity");

        gate.SetResult(new CliProcessResult(0, AgyUsageParserTests.SampleAgyOutput, "", false));
        var results = await Task.WhenAll(t1, t2, t3);

        Assert.AreEqual(1, runner.CallCount, "并发冷查询必须合流，只启动一次子进程");
        Assert.IsTrue(results.All(r => r.IsAvailable && r.Groups.Count == 2));
        Assert.AreEqual(1, results.Count(r => !r.FromCache));
        Assert.AreEqual(2, results.Count(r => r.FromCache));
    }

    [TestMethod]
    public async Task InvalidateCache_ForcesSubsequentQueryToRefresh()
    {
        var runner = new StubRunner((_, _, _, _) => Task.FromResult(
            new CliProcessResult(0, AgyUsageParserTests.SampleAgyOutput, "", false)));
        using var service = new CliQuotaService(new StubLocator(@"C:\agy\agy.exe"), runner);

        await service.GetQuotaAsync("agy");
        Assert.IsNotNull(service.TryGetCachedQuota("agy"));

        service.InvalidateCache("antigravity");
        Assert.IsNull(service.TryGetCachedQuota("agy"));

        await service.GetQuotaAsync("agy");
        Assert.AreEqual(2, runner.CallCount);
    }

    [TestMethod]
    public void Options_EnforcesCacheTtlWithin60To300Seconds()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new CliQuotaOptions(cacheTtl: TimeSpan.FromSeconds(59)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CliQuotaOptions(cacheTtl: TimeSpan.FromSeconds(301)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CliQuotaOptions(commandTimeout: TimeSpan.Zero));

        var valid = new CliQuotaOptions(cacheTtl: TimeSpan.FromSeconds(60), commandTimeout: TimeSpan.FromSeconds(15));
        Assert.AreEqual(TimeSpan.FromSeconds(60), valid.CacheTtl);
        Assert.AreEqual(TimeSpan.FromSeconds(15), valid.CommandTimeout);
    }

    [TestMethod]
    public async Task ProcessRunner_HandlesTimeoutAndNonZeroExit()
    {
        var runner = new ProcessCliUsageCommandRunner();
        if (!OperatingSystem.IsWindows())
            return;

        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var nonZero = await runner.RunAsync(cmd, ["/c", "echo bad 1>&2 & exit /b 7"], TimeSpan.FromSeconds(5));
        Assert.IsFalse(nonZero.TimedOut);
        Assert.AreEqual(7, nonZero.ExitCode);
        Assert.Contains("bad", nonZero.StandardError);

        var timedOut = await runner.RunAsync(
            cmd,
            ["/c", "ping -n 6 127.0.0.1 >nul"],
            TimeSpan.FromMilliseconds(200));
        Assert.IsTrue(timedOut.TimedOut);
    }
}
