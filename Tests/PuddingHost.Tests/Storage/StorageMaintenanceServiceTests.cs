using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingCode.Configuration;
using PuddingCode.Storage;
using PuddingCodeIntelligence.Contracts;
using PuddingCodeIndex.Contracts;
using PuddingHost.Storage;
using PuddingPlatform.Services;
using PuddingPlatform.Services.StorageManagement;

namespace PuddingHost.Tests.Storage;

public sealed class StorageMaintenanceServiceTests : IDisposable
{
    private readonly string _dataRoot = Path.Combine(
        Path.GetTempPath(),
        "PuddingAgent",
        "storage-maintenance-tests",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Preview_And_Execute_Only_Clean_Whitelisted_Derived_Data()
    {
        var paths = PuddingDataPaths.FromRoot(_dataRoot);
        Directory.CreateDirectory(paths.DatabasesRoot);
        Directory.CreateDirectory(Path.Combine(paths.DatabasesRoot, "code-index"));
        var platformPath = Path.Combine(paths.DatabasesRoot, "pudding_platform.db");
        var codeIndexPath = Path.Combine(paths.DatabasesRoot, "code-index", "code_index.db");
        await CreatePlatformDatabaseAsync(platformPath);
        await CreateCodeIndexDatabaseAsync(codeIndexPath);

        using var service = CreateService(paths, out var coordinator);
        await coordinator.StartAsync(CancellationToken.None);
        try
        {
        var analysis = await service.AnalyzeAsync();
        Assert.True(analysis.TotalBytes > 0);
        Assert.True(analysis.Items.Single(item => item.ItemId == "platform.execution-facts").IsProtected);
        Assert.True(analysis.Items.Single(item =>
            item.ItemId == StorageMaintenanceTargetIds.Telemetry).CanClean);
        Assert.Equal(3, analysis.Items.Single(item =>
            item.ItemId == StorageMaintenanceTargetIds.DuplicateIndexes).RowCount);
        Assert.True(analysis.Items.Single(item =>
            item.ItemId == StorageMaintenanceTargetIds.ObsoleteCodeIndexScopes).CanClean);

        var preview = await service.PreviewCleanupAsync(new StorageCleanupPreviewRequest
        {
            TargetIds =
            [
                StorageMaintenanceTargetIds.Telemetry,
                StorageMaintenanceTargetIds.RuntimeActivity,
                StorageMaintenanceTargetIds.DuplicateIndexes,
                StorageMaintenanceTargetIds.ObsoleteCodeIndexScopes,
            ],
            RetentionDays = 14,
            CompactAfterCleanup = false,
        });

        Assert.Equal(12, preview.CandidateRows);
        var result = await service.ExecuteCleanupAsync(preview.PreviewId);
        Assert.Equal(9, result.DeletedRows);
        Assert.Equal(3, result.DroppedIndexes);
        Assert.Equal(1, result.RemovedCodeIndexScopes);

        await using (var connection = await OpenAsync(platformPath))
        {
            Assert.Equal(1, await ScalarAsync(connection, "SELECT COUNT(*) FROM telemetry_metric_events"));
            Assert.Equal(0, await ScalarAsync(connection, "SELECT COUNT(*) FROM context_layer_metric_events"));
            Assert.Equal(1, await ScalarAsync(connection, "SELECT COUNT(*) FROM runtime_activity"));
            Assert.Equal(1, await ScalarAsync(connection, "SELECT COUNT(*) FROM session_event_log"));
            Assert.Equal(1, await ScalarAsync(connection, "SELECT COUNT(*) FROM conversation_events"));
            Assert.Equal(
                0,
                await ScalarAsync(
                    connection,
                    "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name LIKE 'ix_ce_%'"));
            Assert.Equal(
                3,
                await ScalarAsync(
                    connection,
                    "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name LIKE 'IX_conversation_events_%'"));
            // ADR-076：retention 依赖索引收编目录所有权，不再作为“废弃索引”删除。
            Assert.Equal(
                1,
                await ScalarAsync(
                    connection,
                    "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='ix_retention_conversation_events_committed_at'"));
        }

        await using (var connection = await OpenAsync(codeIndexPath))
        {
            Assert.Equal(
                0,
                await ScalarAsync(
                    connection,
                    "SELECT COUNT(*) FROM CodeProjects WHERE ProjectId='stale-scope'"));
            Assert.Equal(
                1,
                await ScalarAsync(
                    connection,
                    "SELECT COUNT(*) FROM CodeProjects WHERE ProjectId='active-scope'"));
            Assert.Equal(
                0,
                await ScalarAsync(
                    connection,
                    "SELECT COUNT(*) FROM CodeReferences WHERE ProjectId='stale-scope'"));
        }
        }
        finally
        {
            await coordinator.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// 回归（2026-11-13，存储页一屏化 S1）：分析响应必须真的带上两个目录派生的结构化映射。
    ///
    /// <para>
    /// 钉住的是**接线**而不是映射本身的内容：映射正确性由 PuddingPlatformTests 的
    /// <c>StorageDataClassTableMapTests</c> 覆盖，但那些用例直接读静态目录，
    /// 即使把 <c>StorageMaintenanceService</c> 里的 <c>StorageAnalysisEnrichment.Apply</c>
    /// 整行删掉也仍然全绿 —— 线上响应会静默丢掉两个字段而没有一条测试会红。
    /// 本用例走真实的 <see cref="StorageMaintenanceService.AnalyzeAsync"/>，把那一行钉死。
    /// </para>
    /// </summary>
    [Fact]
    public async Task Analyze_AttachesTableMaps_SoTheWiringCannotSilentlyDisappear()
    {
        var paths = PuddingDataPaths.FromRoot(_dataRoot);
        Directory.CreateDirectory(paths.DatabasesRoot);
        var platformPath = Path.Combine(paths.DatabasesRoot, "pudding_platform.db");
        await CreatePlatformDatabaseAsync(platformPath);

        using var service = CreateService(paths, out var coordinator);
        await coordinator.StartAsync(CancellationToken.None);
        try
        {
            var analysis = await service.AnalyzeAsync();

            // 未赋值时这两个字段是共享的只读空字典（纯增量的默认值），所以"非空"就是接线生效的证据。
            Assert.Contains("conversation_events", analysis.TableToDataClasses.Keys);
            Assert.Contains("ChatMessages", analysis.TableProtectionReasons.Keys);

            // 受保护表的数据类答案是**空数组**（可判定），不是缺键。
            Assert.True(analysis.TableToDataClasses.TryGetValue("ChatMessages", out var classes));
            Assert.Empty(classes);
        }
        finally
        {
            await coordinator.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Unsupported_Target_Is_Rejected_Without_Writing()
    {
        var paths = PuddingDataPaths.FromRoot(_dataRoot);
        Directory.CreateDirectory(paths.DatabasesRoot);
        var platformPath = Path.Combine(paths.DatabasesRoot, "pudding_platform.db");
        await CreatePlatformDatabaseAsync(platformPath);
        using var service = CreateService(paths, out var coordinator);
        await coordinator.StartAsync(CancellationToken.None);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.PreviewCleanupAsync(new StorageCleanupPreviewRequest
            {
                TargetIds = ["session_event_log"],
                RetentionDays = 14,
            }));

        try
        {
            await using var connection = await OpenAsync(platformPath);
            Assert.Equal(1, await ScalarAsync(connection, "SELECT COUNT(*) FROM session_event_log"));
        }
        finally
        {
            await coordinator.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Execute_Ignores_Online_Compaction_And_Reports_Reusable_Pages()
    {
        var paths = PuddingDataPaths.FromRoot(_dataRoot);
        Directory.CreateDirectory(paths.DatabasesRoot);
        var platformPath = Path.Combine(paths.DatabasesRoot, "pudding_platform.db");
        await CreatePlatformDatabaseAsync(platformPath);
        using var service = CreateService(paths, out var coordinator);
        await coordinator.StartAsync(CancellationToken.None);
        var preview = await service.PreviewCleanupAsync(new StorageCleanupPreviewRequest
        {
            TargetIds = [StorageMaintenanceTargetIds.Telemetry],
            RetentionDays = 14,
            CompactAfterCleanup = true,
        });

        var result = await service.ExecuteCleanupAsync(preview.PreviewId);

        // ADR-076：在线 VACUUM 已下线——压缩请求被忽略并转换为可复用页说明。
        Assert.Empty(result.CompactedDatabases);
        Assert.Contains(result.Warnings, warning => warning.Contains("VACUUM", StringComparison.Ordinal));
        Assert.Equal(2, result.DeletedRows);
        try
        {
            await using var connection = await OpenAsync(platformPath);
            Assert.Equal(1, await ScalarAsync(connection, "SELECT COUNT(*) FROM telemetry_metric_events"));
            Assert.Equal(0, await ScalarAsync(connection, "SELECT COUNT(*) FROM context_layer_metric_events"));
        }
        finally
        {
            await coordinator.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Execute_Skips_Code_Index_Scope_That_Became_Fresh_After_Preview()
    {
        var paths = PuddingDataPaths.FromRoot(_dataRoot);
        Directory.CreateDirectory(Path.Combine(paths.DatabasesRoot, "code-index"));
        var codeIndexPath = Path.Combine(paths.DatabasesRoot, "code-index", "code_index.db");
        await CreateCodeIndexDatabaseAsync(codeIndexPath);
        using var service = CreateService(paths, out var coordinator);
        await coordinator.StartAsync(CancellationToken.None);
        var preview = await service.PreviewCleanupAsync(new StorageCleanupPreviewRequest
        {
            TargetIds = [StorageMaintenanceTargetIds.ObsoleteCodeIndexScopes],
            RetentionDays = 14,
            CompactAfterCleanup = false,
        });

        await using (var connection = await OpenAsync(codeIndexPath))
        {
            await ExecuteAsync(
                connection,
                "UPDATE CodeProjects SET UpdatedAtUtc = $fresh WHERE ProjectId = 'stale-scope'",
                ("$fresh", DateTimeOffset.UtcNow.ToString("O")));
        }

        var result = await service.ExecuteCleanupAsync(preview.PreviewId);

        // 新语义：执行时按当前状态重新查找，预览后恢复 fresh 的作用域静默跳过。
        Assert.Equal(0, result.RemovedCodeIndexScopes);
        try
        {
        await using var verification = await OpenAsync(codeIndexPath);
        Assert.Equal(
            1,
            await ScalarAsync(
                verification,
                "SELECT COUNT(*) FROM CodeProjects WHERE ProjectId='stale-scope'"));
        }
        finally
        {
            await coordinator.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// U3-G1 A1: a scope whose only fault is "a run was interrupted" (Status=Registering, ScopeState NULL,
    /// stale) must not be a cleanup candidate. The repository-root scope of the live index DB is exactly
    /// this shape (1083 files / 34848 symbols / 96849 relations / 143587 references) - one manual cleanup
    /// used to DELETE all of it together with the registration row.
    /// </summary>
    [Fact]
    public async Task Interrupted_Scope_Is_Not_A_Cleanup_Candidate()
    {
        var paths = PuddingDataPaths.FromRoot(_dataRoot);
        var codeIndexPath = Path.Combine(paths.DatabasesRoot, "code-index", "code_index.db");
        await CreateInterruptedCodeIndexDatabaseAsync(codeIndexPath);

        var candidates = await StorageMaintenanceQueries.FindObsoleteCodeIndexScopesAsync(
            codeIndexPath, DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.Empty(candidates);

        var handler = new CodeIndexScopeCleanupHandler(
            paths, new IdleCodeIndexScheduler(), NullLogger<CodeIndexScopeCleanupHandler>.Instance);

        var estimate = await handler.EstimateAsync(DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.Equal(0, estimate.CandidateCount);
        Assert.Empty(estimate.PreviewItems);

        var execution = await handler.ExecuteRoundAsync(DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.Equal(0, execution.ProcessedCount);
        Assert.Equal(0, execution.UnitCount);

        await using var connection = await OpenAsync(codeIndexPath);
        Assert.Equal(
            1,
            await ScalarAsync(connection,
                "SELECT COUNT(*) FROM CodeProjects WHERE ProjectId='interrupted-scope'"));
        foreach (var table in StorageMaintenanceQueries.CodeIndexArtifactTables)
        {
            Assert.Equal(
                1,
                await ScalarAsync(connection,
                    $"SELECT COUNT(*) FROM {table} WHERE ProjectId='interrupted-scope'"));
        }
    }

    /// <summary>
    /// U3-G1 A2: the pre-existing delete semantics must be untouched. The 'Covered' / 'Removed' scoped rows
    /// are deliberately FRESH - the first clause never looked at age, and it still does not. A 'Removed' /
    /// 'Failed' row with no ScopeState keeps its old (deletable) behaviour.
    /// </summary>
    [Fact]
    public async Task Delete_Predicate_Keeps_Its_Existing_Semantics()
    {
        var paths = PuddingDataPaths.FromRoot(_dataRoot);
        var codeIndexPath = Path.Combine(paths.DatabasesRoot, "code-index", "code_index.db");
        await CreateScopeSemanticsDatabaseAsync(codeIndexPath);

        var candidates = await StorageMaintenanceQueries.FindObsoleteCodeIndexScopesAsync(
            codeIndexPath, DateTimeOffset.UtcNow, CancellationToken.None);

        var ids = candidates
            .Select(candidate => candidate.ProjectId)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(
            new[] { "covered-fresh", "failed-stale", "removed-fresh", "removed-null-stale" },
            ids);
        Assert.DoesNotContain(candidates, candidate => candidate.ProjectId == InterruptedScopeId);
        Assert.DoesNotContain(candidates, candidate => candidate.ProjectId == "active-null-stale");
    }

    [Fact]
    public async Task LegacyActiveChild_RequiresCompleteParentIndex_AndManualRecheck()
    {
        var paths = PuddingDataPaths.FromRoot(_dataRoot);
        var path = Path.Combine(paths.DatabasesRoot, "code-index", "code_index.db");
        await using var db = await OpenAsync(path);
        await CreateCodeIndexSchemaAsync(db);
        await ExecuteAsync(db, "ALTER TABLE CodeFiles RENAME COLUMN Value TO FilePath;");
        var root = Path.Combine(_dataRoot, "src");
        var child = Path.Combine(root, "child");
        var file = Path.Combine(child, "one.cs");
        var other = Path.Combine(child, "two.cs");
        await ExecuteAsync(db, """
            INSERT INTO CodeProjects(WorkspaceId, ProjectId, ProjectPath, Status, Source, ScopeState) VALUES
                ('w', 'parent', $root, 'Active', 'Auto', NULL),
                ('w', 'child', $child, 'Active', NULL, NULL),
                ('w', 'pinned', $child, 'Active', 'Pinned', NULL),
                ('w', 'manual', $child, 'Active', 'Manual', NULL),
                ('w', 'registered', $child, 'Active', 'Auto', 'Active'),
                ('w', 'pending', $child, 'Registering', 'Auto', NULL),
                ('w', 'partial', $child, 'Active', 'Auto', NULL),
                ('w', 'empty', $child, 'Active', 'Auto', NULL),
                ('w', 'sibling', $root || '-sibling', 'Active', 'Auto', NULL),
                ('other', 'cross', $child, 'Active', 'Auto', NULL);
            INSERT INTO CodeFiles SELECT WorkspaceId, ProjectId, $file FROM CodeProjects WHERE ProjectId <> 'empty';
            INSERT INTO CodeFiles VALUES ('w', 'partial', $other);
            """, ("$root", root), ("$child", child), ("$file", file), ("$other", other));
        var candidates = await StorageMaintenanceQueries.FindObsoleteCodeIndexScopesAsync(path, DateTimeOffset.UtcNow, default);
        var candidate = Assert.Single(candidates);
        Assert.Equal("child", candidate.ProjectId);
        Assert.Equal("parent", candidate.CoveringProjectId);
        var handler = new CodeIndexScopeCleanupHandler(paths, new IdleCodeIndexScheduler(),
            NullLogger<CodeIndexScopeCleanupHandler>.Instance);
        Assert.Equal(2, (await handler.EstimateAsync(DateTimeOffset.UtcNow, default)).CandidateCount);
        await ExecuteAsync(db, "DELETE FROM CodeFiles WHERE ProjectId='parent'");
        Assert.Empty(await StorageMaintenanceQueries.FindCoveredSubprojectsAsync(db, null, default, candidate));
        Assert.Equal(0, (await handler.ExecuteRoundAsync(DateTimeOffset.UtcNow, default)).ProcessedCount);
        await ExecuteAsync(db, "INSERT INTO CodeFiles VALUES ('w', 'parent', $file)", ("$file", file));
        Assert.Equal(2, (await handler.ExecuteRoundAsync(DateTimeOffset.UtcNow, default)).ProcessedCount);
        Assert.Equal(9, await ScalarAsync(db, "SELECT COUNT(*) FROM CodeProjects"));
        Assert.Equal(0, await ScalarAsync(db, "SELECT COUNT(*) FROM CodeFiles WHERE ProjectId='child'"));
        Assert.Equal(1, await ScalarAsync(db, "SELECT COUNT(*) FROM CodeFiles WHERE ProjectId='parent'"));
    }

    private static StorageMaintenanceService CreateService(
        PuddingDataPaths paths,
        out StorageMaintenanceCoordinator coordinator)
    {
        var jobStore = new StorageMaintenanceJobStore(paths, NullLogger<StorageMaintenanceJobStore>.Instance);
        var executor = new StorageCleanupExecutor(
            paths,
            new RetentionArchiveWriter(paths, NullLogger<RetentionArchiveWriter>.Instance),
            new IStorageDerivedTargetHandler[]
            {
                new CodeIndexScopeCleanupHandler(paths, new IdleCodeIndexScheduler(), NullLogger<CodeIndexScopeCleanupHandler>.Instance),
                new RedundantIndexCleanupHandler(paths, NullLogger<RedundantIndexCleanupHandler>.Instance),
            },
            NullLogger<StorageCleanupExecutor>.Instance);
        coordinator = new StorageMaintenanceCoordinator(
            jobStore,
            executor,
            [],
            paths,
            NullLogger<StorageMaintenanceCoordinator>.Instance);
        return new StorageMaintenanceService(
            paths,
            new IdleCodeIndexScheduler(),
            coordinator,
            NullLogger<StorageMaintenanceService>.Instance);
    }

    private const string InterruptedScopeId = "interrupted-scope";

    private static async Task CreateInterruptedCodeIndexDatabaseAsync(string path)
    {
        await using var connection = await OpenAsync(path);
        await CreateCodeIndexSchemaAsync(connection);
        var stale = DateTimeOffset.UtcNow.AddDays(-3).ToString("O");
        await ExecuteAsync(connection, """
            INSERT INTO CodeProjects VALUES
                ('default', 'interrupted-scope', 'C:\interrupted', 'Registering', 'interrupted',
                 $stale, $stale, NULL, NULL);
            INSERT INTO CodeFiles VALUES ('default', 'interrupted-scope', 'x');
            INSERT INTO CodeSymbols VALUES ('default', 'interrupted-scope', 'x');
            INSERT INTO CodeRelations VALUES ('default', 'interrupted-scope', 'x');
            INSERT INTO CodeReferences VALUES ('default', 'interrupted-scope', 'x');
            INSERT INTO CodeIndexRuns VALUES ('default', 'interrupted-scope', 'x');
            """, ("$stale", stale));
    }

    private static async Task CreateScopeSemanticsDatabaseAsync(string path)
    {
        await using var connection = await OpenAsync(path);
        await CreateCodeIndexSchemaAsync(connection);
        var stale = DateTimeOffset.UtcNow.AddDays(-3).ToString("O");
        var fresh = DateTimeOffset.UtcNow.ToString("O");
        await ExecuteAsync(connection, """
            INSERT INTO CodeProjects VALUES
                ('default', 'covered-fresh', 'C:\covered', 'Active', 'covered', $fresh, $fresh, 'Auto', 'Covered'),
                ('default', 'removed-fresh', 'C:\removed', 'Removed', 'removed', $fresh, $fresh, 'Auto', 'Removed'),
                ('default', 'removed-null-stale', 'C:\removed2', 'Removed', 'removed2', $stale, $stale, NULL, NULL),
                ('default', 'failed-stale', 'C:\failed', 'Failed', 'failed', $stale, $stale, NULL, NULL),
                ('default', 'interrupted-scope', 'C:\interrupted', 'Registering', 'interrupted', $stale, $stale, NULL, NULL),
                ('default', 'active-null-stale', 'C:\active', 'Active', 'active', $stale, $stale, NULL, NULL);
            """, ("$stale", stale), ("$fresh", fresh));
    }

    private static Task CreateCodeIndexSchemaAsync(SqliteConnection connection) =>
        ExecuteAsync(connection, """
            CREATE TABLE CodeProjects (
                WorkspaceId TEXT NOT NULL,
                ProjectId TEXT NOT NULL,
                ProjectPath TEXT,
                Status TEXT NOT NULL,
                DisplayName TEXT,
                AddedAtUtc TEXT,
                UpdatedAtUtc TEXT,
                Source TEXT,
                ScopeState TEXT,
                PRIMARY KEY (WorkspaceId, ProjectId));
            CREATE TABLE CodeFiles (WorkspaceId TEXT, ProjectId TEXT, Value TEXT);
            CREATE TABLE CodeSymbols (WorkspaceId TEXT, ProjectId TEXT, Value TEXT);
            CREATE TABLE CodeRelations (WorkspaceId TEXT, ProjectId TEXT, Value TEXT);
            CREATE TABLE CodeReferences (WorkspaceId TEXT, ProjectId TEXT, Value TEXT);
            CREATE TABLE CodeIndexRuns (WorkspaceId TEXT, ProjectId TEXT, Value TEXT);
            """);

    private static async Task CreatePlatformDatabaseAsync(string path)
    {
        await using var connection = await OpenAsync(path);
        await ExecuteAsync(connection, """
            CREATE TABLE telemetry_metric_events (Id INTEGER PRIMARY KEY, occurred_at_utc TEXT NOT NULL);
            CREATE TABLE context_layer_metric_events (Id INTEGER PRIMARY KEY, occurred_at_utc TEXT NOT NULL);
            CREATE TABLE runtime_activity (Id INTEGER PRIMARY KEY, started_at_utc TEXT NOT NULL);
            CREATE TABLE session_event_log (Id INTEGER PRIMARY KEY, recorded_at TEXT NOT NULL);
            CREATE TABLE conversation_events (
                Id INTEGER PRIMARY KEY,
                conversation_id TEXT NOT NULL,
                sequence INTEGER NOT NULL,
                event_id TEXT NOT NULL,
                turn_id TEXT NOT NULL,
                type TEXT NOT NULL,
                committed_at TEXT NOT NULL);

            CREATE UNIQUE INDEX IX_conversation_events_conversation_id_sequence
                ON conversation_events(conversation_id, sequence);
            CREATE UNIQUE INDEX IX_conversation_events_event_id
                ON conversation_events(event_id);
            CREATE INDEX IX_conversation_events_turn_id_type
                ON conversation_events(turn_id, type);
            CREATE UNIQUE INDEX ix_ce_seq ON conversation_events(conversation_id, sequence);
            CREATE UNIQUE INDEX ix_ce_eid ON conversation_events(event_id);
            CREATE INDEX ix_ce_turn ON conversation_events(turn_id, type);
            CREATE INDEX ix_retention_conversation_events_committed_at
                ON conversation_events(committed_at);
            """);

        var old = DateTimeOffset.UtcNow.AddDays(-30).ToString("O");
        var fresh = DateTimeOffset.UtcNow.AddDays(-1).ToString("O");
        await ExecuteAsync(connection, """
            INSERT INTO telemetry_metric_events VALUES (1, $old), (2, $fresh);
            INSERT INTO context_layer_metric_events VALUES (1, $old);
            INSERT INTO runtime_activity VALUES (1, $old), (2, $fresh);
            INSERT INTO session_event_log VALUES (1, $old);
            INSERT INTO conversation_events
                VALUES (1, 'conversation-1', 1, 'event-1', 'turn-1', 'delta', $old);
            """, ("$old", old), ("$fresh", fresh));
    }

    private static async Task CreateCodeIndexDatabaseAsync(string path)
    {
        await using var connection = await OpenAsync(path);
        await ExecuteAsync(connection, """
            CREATE TABLE CodeProjects (
                WorkspaceId TEXT NOT NULL,
                ProjectId TEXT NOT NULL,
                ProjectPath TEXT,
                Status TEXT NOT NULL,
                DisplayName TEXT,
                AddedAtUtc TEXT,
                UpdatedAtUtc TEXT,
                Source TEXT,
                ScopeState TEXT,
                PRIMARY KEY (WorkspaceId, ProjectId));
            CREATE TABLE CodeFiles (WorkspaceId TEXT, ProjectId TEXT, Value TEXT);
            CREATE TABLE CodeSymbols (WorkspaceId TEXT, ProjectId TEXT, Value TEXT);
            CREATE TABLE CodeRelations (WorkspaceId TEXT, ProjectId TEXT, Value TEXT);
            CREATE TABLE CodeReferences (WorkspaceId TEXT, ProjectId TEXT, Value TEXT);
            CREATE TABLE CodeIndexRuns (WorkspaceId TEXT, ProjectId TEXT, Value TEXT);
            """);
        var stale = DateTimeOffset.UtcNow.AddDays(-3).ToString("O");
        var fresh = DateTimeOffset.UtcNow.ToString("O");
        await ExecuteAsync(connection, """
            INSERT INTO CodeProjects VALUES
                ('default', 'stale-scope', 'C:\stale', 'Failed', 'stale', $stale, $stale, NULL, NULL),
                ('default', 'active-scope', 'C:\active', 'Active', 'active', $fresh, $fresh, 'Auto', 'Active');
            INSERT INTO CodeFiles VALUES ('default', 'stale-scope', 'x');
            INSERT INTO CodeSymbols VALUES ('default', 'stale-scope', 'x');
            INSERT INTO CodeRelations VALUES ('default', 'stale-scope', 'x');
            INSERT INTO CodeReferences VALUES ('default', 'stale-scope', 'x');
            INSERT INTO CodeIndexRuns VALUES ('default', 'stale-scope', 'x');
            INSERT INTO CodeReferences VALUES ('default', 'active-scope', 'x');
            """, ("$stale", stale), ("$fresh", fresh));
    }

    private static async Task<SqliteConnection> OpenAsync(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        await connection.OpenAsync();
        return connection;
    }

    private static async Task ExecuteAsync(
        SqliteConnection connection,
        string sql,
        params (string Name, object Value)[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> ScalarAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataRoot))
            Directory.Delete(_dataRoot, recursive: true);
    }

    private sealed class IdleCodeIndexScheduler : ICodeIndexScheduler
    {
        public void Enqueue(string workspaceId, string scopeId) { }
        public int GetQueueDepth(string workspaceId) => 0;
        public bool IsIndexing(string workspaceId, string scopeId) => false;
    }
}
