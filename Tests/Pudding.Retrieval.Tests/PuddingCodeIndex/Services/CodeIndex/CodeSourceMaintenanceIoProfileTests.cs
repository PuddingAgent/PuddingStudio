using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingCodeIndex.Contracts;
using PuddingCodeIndex.Services.CodeIndex;
using PuddingCodeIndex.Storage;

namespace PuddingCodeIndexTests.Services.CodeIndex;

/// <summary>
/// D4 磁盘 I/O 画像门禁（2026-10-02）：用可计数的装饰器**量**新链路读多少盘，而不是靠断言「应该很快」。
/// <para>
/// 被量化的三件事（正是诊断报告关心的放大）：
/// <list type="number">
///   <item><description>单文件改动 + 提示 ⇒ **零次全树枚举**、只读那一个文件的内容；</description></item>
///   <item><description>周期性完整校准 + 指纹全未变 ⇒ 有枚举但**零次内容读**；</description></item>
///   <item><description>完整校准 + 一个文件变了 ⇒ 只读那一个文件的内容（其余凭指纹跳过）。</description></item>
/// </list>
/// </para>
/// </summary>
[TestClass]
[TestCategory("Component.PuddingCodeIndex")]
[TestCategory("Domain.Retrieval")]
public sealed class CodeSourceMaintenanceIoProfileTests : IDisposable
{
    private const string WorkspaceId = "ws-io";
    private const string ScopeId = "scope-io";

    private string _root = null!;
    private string _scopeRoot = null!;
    private SqliteCodeIndexStore _store = null!;
    private DateTimeOffset _now = DateTimeOffset.UtcNow.AddHours(1);

    [TestInitialize]
    public void Initialize()
    {
        _root = Path.Combine(Path.GetTempPath(), "pudding-d4-io-profile-tests", Guid.NewGuid().ToString("N"));
        _scopeRoot = Path.Combine(_root, "repo", "src");
        Directory.CreateDirectory(_scopeRoot);
        _store = new SqliteCodeIndexStore(Path.Combine(_root, "db", "code-index.db"));
    }

    private string WriteFile(string name, string content)
    {
        var path = Path.Combine(_scopeRoot, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private (CodeSourceMaintenanceCoordinator Coordinator, CountingScanner Scanner, CountingReader Reader) Arrange()
    {
        var scanner = new CountingScanner(new FileSystemCodeSourceScanner(new PermissiveIgnoreRules()));
        var reader = new CountingReader();
        var scanService = new CodeSourceScanService(
            scanner, _store, new FixedTimeProvider(() => _now), logger: NullLogger<CodeSourceScanService>.Instance);

        var coordinator = new CodeSourceMaintenanceCoordinator(
            scanService,
            _store,
            _store,
            new ScriptedBatchUpdater(),
            _store,
            reader,
            new FixedTimeProvider(() => _now),
            NullLogger<CodeSourceMaintenanceCoordinator>.Instance);

        return (coordinator, scanner, reader);
    }

    private CodeSourceMaintenanceRunOptions Options(bool targeted, params string[] hints) =>
        new(
            [new CodeConsumerInputFingerprint("C#", "policy-1", "semantic-1")],
            ProjectFilePaths: [],
            WatcherHints: hints.Length == 0 ? null : hints,
            Targeted: targeted);

    [TestMethod]
    public async Task ASingleFileChangeWalksNoTreeAndReadsExactlyThatFile()
    {
        var changed = WriteFile("A.cs", "class A { }");
        WriteFile("B.cs", "class B { }");
        WriteFile("nested/C.cs", "class C { }");

        var (coordinator, scanner, reader) = Arrange();
        var result = await coordinator.RunAsync(
            WorkspaceId, ScopeId, _scopeRoot, Options(targeted: true, changed));

        Assert.AreEqual(1, result.ExtractedFileCount);
        Assert.AreEqual(0, scanner.FullScanCount, "提示驱动的批次绝不能遍历整棵树");
        Assert.AreEqual(1, scanner.ProbeCount);
        Assert.AreEqual(1, reader.ReadCount, "只应读被改动的那一个文件的内容（其余靠指纹跳过）");
        Assert.AreEqual(0, result.RetryableFileCount);
    }

    [TestMethod]
    public async Task APeriodicFullCalibrationReadsNoContentWhenEveryFingerprintMatches()
    {
        var first = WriteFile("A.cs", "class A { }");
        var second = WriteFile("B.cs", "class B { }");

        var (coordinator, scanner, reader) = Arrange();

        // 第一轮：两个文件都新 ⇒ 各读一次内容并提交指纹。
        var initial = await coordinator.RunAsync(
            WorkspaceId, ScopeId, _scopeRoot, Options(targeted: true, first, second));
        Assert.AreEqual(2, initial.ExtractedFileCount);
        Assert.AreEqual(2, reader.ReadCount);

        scanner.Reset();
        reader.Reset();

        // 第二轮：周期性完整校准，磁盘没变 ⇒ 枚举一次，但**不读任何正文**。
        var calibration = await coordinator.RunAsync(
            WorkspaceId, ScopeId, _scopeRoot, Options(targeted: false));

        Assert.AreEqual(1, scanner.FullScanCount, "周期校准必须完整枚举");
        Assert.AreEqual(0, scanner.ProbeCount);
        Assert.AreEqual(0, reader.ReadCount, "指纹全未变 ⇒ 一次正文都不该读（这正是旧路径的放大来源）");
        Assert.AreEqual(0, calibration.ExtractedFileCount);
    }

    [TestMethod]
    public async Task AFullCalibrationReadsOnlyTheFileThatActuallyChanged()
    {
        var first = WriteFile("A.cs", "class A { }");
        var second = WriteFile("B.cs", "class B { }");

        var (coordinator, scanner, reader) = Arrange();
        await coordinator.RunAsync(WorkspaceId, ScopeId, _scopeRoot, Options(targeted: true, first, second));

        scanner.Reset();
        reader.Reset();

        // 只改一个文件的正文（并把长度/时间真正改掉）。
        await File.WriteAllTextAsync(first, "class A { int Extra; }");

        var calibration = await coordinator.RunAsync(
            WorkspaceId, ScopeId, _scopeRoot, Options(targeted: false));

        Assert.AreEqual(1, scanner.FullScanCount);
        Assert.AreEqual(1, reader.ReadCount, "只有真正变了的那一个文件需要读正文");
        Assert.AreEqual(1, calibration.ExtractedFileCount);
    }

    [TestMethod]
    public async Task ASecondTargetedRunForAnUnchangedHintReadsOnceAndSkipsExtraction()
    {
        var file = WriteFile("A.cs", "class A { }");

        var (coordinator, scanner, reader) = Arrange();
        await coordinator.RunAsync(WorkspaceId, ScopeId, _scopeRoot, Options(targeted: true, file));
        Assert.AreEqual(1, reader.ReadCount);

        scanner.Reset();
        reader.Reset();

        // 同一个提示再来一次（例如编辑器抖动/重复事件）：
        // 提示 ⇒ 必须核验内容（1 次读盘），但指纹一致 ⇒ **不该再惊动语言侧**。
        var again = await coordinator.RunAsync(WorkspaceId, ScopeId, _scopeRoot, Options(targeted: true, file));

        Assert.AreEqual(0, scanner.FullScanCount, "仍然不许遍历整棵树");
        Assert.AreEqual(1, reader.ReadCount, "提示要求核验内容：这次读盘是设计内的代价");
        Assert.AreEqual(1, again.ReusedFileCount, "指纹一致 ⇒ 只刷新消费者视图");
        Assert.AreEqual(0, again.ExtractedFileCount, "内容没变就不该启动提取器（一次提取远贵于一次读盘）");
        Assert.AreEqual(0, again.RetryableFileCount);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // temp 目录清理是 best-effort
        }
    }

    /// <summary>计数装饰器：分别记录「全树枚举」与「按路径观测」的次数，并转发给真实扫描器。</summary>
    /// <summary>
    /// 门禁（2026-10-28）：「本轮没被观测到」不得被写成失败重试。
    /// <para>
    /// 现场依据：提示驱动轮日志每轮 `deferred≈6760`，而 retry 表里正好 6756 条
    /// reason="the round reached no conclusion for this path"、Attempts 全为 1 —— 即每轮
    /// 把未观测路径当失败新写一遍。后果是写放大 + unresolved 被污染成「一堆坏文件」+ 真故障无法归因。
    /// </para>
    /// <para>
    /// 断言两端：① 提示轮过后重试表仍为空；② 未观测路径不计入 RetryableFileCount。
    /// </para>
    /// </summary>
    [TestMethod]
    public async Task TargetedRoundDoesNotRecordUnobservedPathsAsRetries()
    {
        var a = WriteFile("A.cs", "class A { }");
        WriteFile("B.cs", "class B { }");
        WriteFile("C.cs", "class C { }");

        var (coordinator, _, _) = Arrange();

        var full = await coordinator.RunAsync(WorkspaceId, ScopeId, _scopeRoot, Options(targeted: false));
        Assert.IsTrue(full.ScanComplete, "完整校准必须完整，否则本用例的前提不成立");

        var afterFull = await _store.LoadSourceMaintenanceAsync(WorkspaceId, ScopeId);
        Assert.AreEqual(3, afterFull.Manifest.Count, "三条路径都应进 manifest");
        Assert.AreEqual(0, afterFull.Ledger.PendingRetries.Count, "完整校准后不应有待重试");

        // 只提示 A：B、C 本轮「没被观测到」。它们不是失败，状态应原样保留。
        var targeted = await coordinator.RunAsync(WorkspaceId, ScopeId, _scopeRoot, Options(targeted: true, a));

        var afterTargeted = await _store.LoadSourceMaintenanceAsync(WorkspaceId, ScopeId);
        Assert.AreEqual(
            0,
            afterTargeted.Ledger.PendingRetries.Count,
            "提示轮不得把未观测路径写成失败重试（否则每轮白写数千行，且真故障无法归因）");
        Assert.AreEqual(0, targeted.RetryableFileCount, "未观测 ≠ 未解决");
    }

    /// <summary>
    /// 门禁（2026-10-28）：校准轮必须报出「请求了多少条提取」与「多少条提取失败」。
    /// <para>
    /// 依据：当时只看到 reindex=2540 / reuse=4229，却无法回答「那些提取是失败了还是没写回」，
    /// 只能翻已轮转掉的日志考古。这两个计数把该问题变成可读的事实。
    /// </para>
    /// </summary>
    [TestMethod]
    public async Task CalibrationLogsExtractionRequestedAndFailedCounts()
    {
        WriteFile("A.cs", "class A { }");
        WriteFile("B.cs", "class B { }");

        var scanner = new CountingScanner(new FileSystemCodeSourceScanner(new PermissiveIgnoreRules()));
        var reader = new CountingReader();
        var logger = new CodeIndexRecordingLogger<CodeSourceMaintenanceCoordinator>();
        var scanService = new CodeSourceScanService(
            scanner, _store, new FixedTimeProvider(() => _now), logger: NullLogger<CodeSourceScanService>.Instance);
        var coordinator = new CodeSourceMaintenanceCoordinator(
            scanService, _store, _store, new ScriptedBatchUpdater(), _store, reader,
            new FixedTimeProvider(() => _now), logger);

        await coordinator.RunAsync(WorkspaceId, ScopeId, _scopeRoot, Options(targeted: false));

        Assert.IsTrue(
            logger.Contains(LogLevel.Information, "2 extract-requested"),
            "必须报出本轮请求了多少条提取，否则无法区分「提取失败」与「没写回」");
        Assert.IsTrue(
            logger.Contains(LogLevel.Information, "0 extract-failed"),
            "本用例里两条提取都应成功，失败数必须为 0");
    }

    /// <summary>
    /// 门禁（2026-10-28）：stat 变了、内容没变 ⇒ 复用分支必须把**本轮读到的** stat 写回 manifest。
    /// <para>
    /// 曾经的写法是把 manifest 里那份**旧**指纹原样写回去，于是下一轮扫描又判 StatChanged。
    /// 现场：全仓 2528 条陈旧行，每次校准都把它们的内容重读一遍（reindex=2540 永不收敛）。
    /// 断言的就是「回写值 == 当下磁盘值」——旧实现下它必然等于那份更早的时刻。
    /// </para>
    /// </summary>
    [TestMethod]
    public async Task ReusedPathRefreshesTheCommittedStatSoTheDetectorStopsFlaggingIt()
    {
        var path = WriteFile("A.cs", "class A { }");

        var (coordinator, _, _) = Arrange();
        await coordinator.RunAsync(WorkspaceId, ScopeId, _scopeRoot, Options(targeted: false));

        var before = await _store.LoadSourceMaintenanceAsync(WorkspaceId, ScopeId);
        var committed = before.Manifest[path].Fingerprint!;

        // 只动 stat、不动内容（等价于现场：git/build 触碰文件后 mtime 变了）。
        // 刻意取 +2h 而不是「现在」：与已提交值拉开距离，避免文件系统精度把两者拉平。
        File.SetLastWriteTimeUtc(path, committed.LastWriteTimeUtc.AddHours(2).UtcDateTime);
        var diskStat = new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero);
        Assert.AreNotEqual(committed.LastWriteTimeUtc, diskStat, "前提不成立：stat 没拉开距离");

        var round = await coordinator.RunAsync(WorkspaceId, ScopeId, _scopeRoot, Options(targeted: true, path));
        Assert.AreEqual(0, round.ExtractedFileCount, "内容没变就不该重新提取（否则每轮白跑语言侧）");

        var after = await _store.LoadSourceMaintenanceAsync(WorkspaceId, ScopeId);
        var refreshed = after.Manifest[path].Fingerprint!;

        Assert.AreEqual(
            committed.ContentHash,
            refreshed.ContentHash,
            "内容没变，已提交的 hash 不得被改动");
        Assert.AreEqual(
            diskStat,
            refreshed.LastWriteTimeUtc,
            "回写的必须是本轮读到的 stat；写回旧值会让检测器每轮重判 StatChanged（原地跑步机）");
    }

    private sealed class CountingScanner : ICodeSourceScanner, ICodeSourcePathProbe
    {
        private readonly FileSystemCodeSourceScanner _inner;

        public CountingScanner(FileSystemCodeSourceScanner inner) => _inner = inner;

        public int FullScanCount { get; private set; }

        public int ProbeCount { get; private set; }

        public void Reset()
        {
            FullScanCount = 0;
            ProbeCount = 0;
        }

        public Task<CodeSourceScanOutcome> ScanAsync(string rootPath, CancellationToken cancellationToken = default)
        {
            FullScanCount++;
            return _inner.ScanAsync(rootPath, cancellationToken);
        }

        public Task<CodeSourceScanOutcome> ObserveAsync(
            IReadOnlyCollection<string> absolutePaths, CancellationToken cancellationToken = default)
        {
            ProbeCount++;
            return _inner.ObserveAsync(absolutePaths, cancellationToken);
        }
    }

    /// <summary>计数稳定读取次数（真实实现，只多一个计数器）。</summary>
    private sealed class CountingReader : CodeSourceFingerprintReader
    {
        public int ReadCount { get; private set; }

        public void Reset() => ReadCount = 0;

        public override Task<CodeSourceReadResult> ReadAsync(
            string filePath, CancellationToken cancellationToken = default)
        {
            ReadCount++;
            return base.ReadAsync(filePath, cancellationToken);
        }
    }

    private sealed class ScriptedBatchUpdater : ICodeIndexFileBatchUpdater
    {
        public Task<CodeIndexFileBatchResult> UpdateFilesAsync(
            CodeWorkspaceDescriptor workspace,
            IReadOnlyCollection<string> filePaths,
            CodeIndexBatchContext context,
            CancellationToken cancellationToken = default)
        {
            var outcomes = filePaths
                .Select(path => new CodeFileIndexOutcome(
                    path,
                    CodeIndexConsumerStatus.Applied,
                    new CodeFileIndexPayload(
                        path,
                        [new CodeSymbolRecord(workspace.WorkspaceId, workspace.ProjectId, path, $"sym:{path}",
                            "Symbol", CodeSymbolKind.Class, 1, 2, "class Symbol", null)],
                        [],
                        [],
                        "C#")))
                .ToArray();

            return Task.FromResult(new CodeIndexFileBatchResult(
                outcomes, context.ConfigurationFingerprint, "io-profile-session"));
        }
    }

    private sealed class PermissiveIgnoreRules : ICodeSourceIgnoreRules
    {
        public bool IsIgnored(string absolutePath, bool isDirectory) => false;
    }

    private sealed class FixedTimeProvider : TimeProvider
    {
        private readonly Func<DateTimeOffset> _now;

        public FixedTimeProvider(Func<DateTimeOffset> now) => _now = now;

        public override DateTimeOffset GetUtcNow() => _now();
    }
}
