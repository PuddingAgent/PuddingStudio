using PuddingCode.Tools.Retrieval;
using PuddingRuntime.Services.Tools;

namespace PuddingRuntimeTests.Tools;

[TestClass]
[TestCategory("Component.PuddingRuntime")]
public sealed class FileSearchBudgetTests
{
    [TestMethod]
    public async Task EmptyDirectoriesConsumeBudget_WithoutClaimingNoMatch()
    {
        var root = Path.Combine(Path.GetTempPath(), $"file-search-budget-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            for (var i = 0; i < 10; i++)
                Directory.CreateDirectory(Path.Combine(root, $"empty-{i}"));
            var provider = new BuiltInRecursiveFileSearchProvider(TimeProvider.System, TimeSpan.FromSeconds(10), 3);
            var result = await provider.SearchWithCoverageAsync(root, "missing.cs", true, 30, false, CancellationToken.None);
            Assert.AreEqual(0, result.Paths.Count);
            Assert.AreEqual(RetrievalCoverageStatus.Truncated, result.Coverage.Status);
            Assert.IsFalse(result.Coverage.IsComplete);
            StringAssert.Contains(string.Join(' ', result.Coverage.Reasons), "3 entries");
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public async Task PrunedNoiseDirectories_AreReportedAsSkipped()
    {
        // 枚举阶段剪枝必须记账：上层要用这个数证明「磁盘上确实有、只是被策略挡住了」，
        // 否则剪枝后会拿不到证据，把有匹配的目录谎报成 no_match。
        var root = Path.Combine(Path.GetTempPath(), $"file-search-noiseskip-{Guid.NewGuid():N}");
        var bin = Path.Combine(root, "bin");
        Directory.CreateDirectory(bin);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(bin, "match.cs"), "");
            var provider = new BuiltInRecursiveFileSearchProvider(
                TimeProvider.System, TimeSpan.FromSeconds(10), 100);

            var pruned = await provider.SearchWithCoverageAsync(root, "*.cs", true, 30, true, CancellationToken.None);
            Assert.AreEqual(0, pruned.Paths.Count);
            Assert.AreEqual(1, pruned.NoiseDirectoriesSkipped);

            var kept = await provider.SearchWithCoverageAsync(root, "*.cs", true, 30, false, CancellationToken.None);
            Assert.AreEqual(1, kept.Paths.Count);
            Assert.AreEqual(0, kept.NoiseDirectoriesSkipped);
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public async Task TimeBudgetReturnsTimeout_AndPreservesMatches()
    {
        var root = Path.Combine(Path.GetTempPath(), $"file-search-deadline-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "match.cs"), "");
            var provider = new BuiltInRecursiveFileSearchProvider(new AdvancingClock(), TimeSpan.FromSeconds(2), 100);
            var result = await provider.SearchWithCoverageAsync(root, "*.cs", true, 30, false, CancellationToken.None);
            Assert.AreEqual(1, result.Paths.Count);
            Assert.AreEqual(RetrievalCoverageStatus.Timeout, result.Coverage.Status);
            Assert.IsFalse(result.Coverage.IsComplete);
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public async Task CancelledSearchDoesNotEnumerateOrReturnSuccessfulEmptyResult()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var provider = new BuiltInRecursiveFileSearchProvider();
        await Assert.ThrowsAsync<OperationCanceledException>(() => provider.SearchWithCoverageAsync(
            "directory-does-not-exist", "*", true, 30, false, cancellation.Token));
        await Assert.ThrowsAsync<OperationCanceledException>(() => provider.SearchAsync(
            "directory-does-not-exist", "*", true, 30, cancellation.Token));
    }

    [TestMethod]
    public async Task CancellationDuringTraversalIsObservedBeforeNextEntry()
    {
        var root = Path.Combine(Path.GetTempPath(), $"file-search-cancel-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "match.cs"), "");
            using var cancellation = new CancellationTokenSource();
            var clock = new AdvancingClock { OnTick = tick => { if (tick == 2) cancellation.Cancel(); } };
            var provider = new BuiltInRecursiveFileSearchProvider(clock, TimeSpan.FromSeconds(10), 100);
            await Assert.ThrowsAsync<OperationCanceledException>(() => provider.SearchWithCoverageAsync(
                root, "*", true, 30, false, cancellation.Token));
        }
        finally { Directory.Delete(root, true); }
    }

    /// <summary>
    /// 同一棵目录树、同一份条目预算，只改 excludeNoiseDirectories：
    /// 对照组被 bin 吃满预算 → 无法证实完整；处理组跳过 bin → 枚举自然完成。
    /// 这是“噪声目录不得占用枚举预算”的直接判据（2026-11-15：本仓 Source 958,920 条中 97.2% 是噪声，
    /// 基线枚举永远撞 50,000 上限 → 每次搜索都报 partial）。
    /// </summary>
    [TestMethod]
    public async Task NoiseDirectoriesArePrunedFromTheEnumerationBudget()
    {
        var root = Path.Combine(Path.GetTempPath(), $"file-search-prune-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "a.cs"), "");
            await File.WriteAllTextAsync(Path.Combine(root, "b.cs"), "");
            var bin = Directory.CreateDirectory(Path.Combine(root, "bin"));
            for (var i = 0; i < 10; i++)
                await File.WriteAllTextAsync(Path.Combine(bin.FullName, $"n{i}.cs"), "");

            var provider = new BuiltInRecursiveFileSearchProvider(TimeProvider.System, TimeSpan.FromSeconds(10), 5);

            var unpruned = await provider.SearchWithCoverageAsync(root, "*.cs", true, 30, false, CancellationToken.None);
            Assert.AreEqual(RetrievalCoverageStatus.Truncated, unpruned.Coverage.Status);

            var pruned = await provider.SearchWithCoverageAsync(root, "*.cs", true, 30, true, CancellationToken.None);
            Assert.AreEqual(RetrievalCoverageStatus.Complete, pruned.Coverage.Status);
            CollectionAssert.AreEquivalent(
                new[] { Path.Combine(root, "a.cs"), Path.Combine(root, "b.cs") },
                pruned.Paths.ToArray());
        }
        finally { Directory.Delete(root, true); }
    }

    /// <summary>ls -a 通道：不跳过时噪声目录内的文件必须仍可被找到（剪枝是 opt-in）。</summary>
    [TestMethod]
    public async Task NoiseDirectoriesRemainSearchableWhenNotPruned()
    {
        var root = Path.Combine(Path.GetTempPath(), $"file-search-lsa-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "a.cs"), "");
            var bin = Directory.CreateDirectory(Path.Combine(root, "bin"));
            for (var i = 0; i < 10; i++)
                await File.WriteAllTextAsync(Path.Combine(bin.FullName, $"n{i}.cs"), "");

            var provider = new BuiltInRecursiveFileSearchProvider(TimeProvider.System, TimeSpan.FromSeconds(10), 500);
            var result = await provider.SearchWithCoverageAsync(root, "*.cs", true, 30, false, CancellationToken.None);

            Assert.AreEqual(RetrievalCoverageStatus.Complete, result.Coverage.Status);
            Assert.AreEqual(11, result.Paths.Count);
        }
        finally { Directory.Delete(root, true); }
    }

    /// <summary>
    /// 真树探针（环境门控）：在小夹具里证明完还不等于在 958,920 条的真实树上成立。
    /// 设置 PUDDING_FILE_SEARCH_REAL_TREE=<目录> 才跑，否则 Inconclusive。
    /// 判据：同一棵树、同一份 50,000 条目预算，剪枝能完成、不剪枝撞顶。
    /// </summary>
    [TestMethod]
    public async Task RealTree_CompletesWithPrune_AndTruncatesWithout()
    {
        var root = Environment.GetEnvironmentVariable("PUDDING_FILE_SEARCH_REAL_TREE");
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
        {
            Assert.Inconclusive("PUDDING_FILE_SEARCH_REAL_TREE not set; skipping the real-tree probe.");
            return;
        }

        var provider = new BuiltInRecursiveFileSearchProvider(TimeProvider.System, TimeSpan.FromSeconds(60), 50_000);

        var pruned = await provider.SearchWithCoverageAsync(root, "*.csproj", true, 500, true, CancellationToken.None);
        Assert.AreEqual(RetrievalCoverageStatus.Complete, pruned.Coverage.Status,
            $"pruned walk must finish on {root}; reasons: {string.Join("; ", pruned.Coverage.Reasons)}");
        Assert.IsTrue(pruned.Paths.Count >= 100, $"expected a substantial project count, got {pruned.Paths.Count}");

        var unpruned = await provider.SearchWithCoverageAsync(root, "*.csproj", true, 500, false, CancellationToken.None);
        Assert.AreEqual(RetrievalCoverageStatus.Truncated, unpruned.Coverage.Status,
            "without pruning the same tree must still hit the entry cap, otherwise this probe proves nothing");
    }

    private sealed class AdvancingClock : TimeProvider
    {
        private long _ticks;
        public Action<long>? OnTick { get; init; }
        public override long TimestampFrequency => 1;
        public override long GetTimestamp()
        {
            var tick = Interlocked.Increment(ref _ticks);
            OnTick?.Invoke(tick);
            return tick;
        }
    }
}
