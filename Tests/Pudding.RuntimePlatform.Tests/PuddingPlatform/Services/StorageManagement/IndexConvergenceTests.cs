using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingCode.Configuration;
using PuddingHost.Storage;
using PuddingMemoryEngine.Data;
using PuddingPlatform.Data;
using PuddingPlatform.Services.MessageFabric;

namespace PuddingPlatformTests.Services.StorageManagement;

[TestClass]
public sealed class IndexConvergenceTests
{
    [TestMethod]
    public async Task BothBootstrappers_ConvergeAfterManualCleanup_AndKeepDistinctDefinitions()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var paths = PuddingDataPaths.FromRoot(root.FullName);
            Directory.CreateDirectory(paths.DatabasesRoot);
            string Connection(string file) => $"Data Source={Path.Combine(paths.DatabasesRoot, file)};Pooling=False";
            var services = new ServiceCollection().AddLogging();
            services.AddMemoryDatabases(Connection("pudding_memory.db"));
            services.AddDbContext<PlatformDbContext>(o => o.UseSqlite(Connection("pudding_platform.db")));
            await using var provider = services.BuildServiceProvider();
            var platform = provider.GetRequiredService<PlatformDbContext>();
            await platform.Database.EnsureCreatedAsync();
            await MessageFabricSchemaBootstrapper.EnsureCreatedAsync(platform);
            await MemoryDatabaseRegistration.EnsureInitializedAsync(provider);
            await using var memory = provider.GetRequiredService<IDbContextFactory<MemoryLibraryDbContext>>().CreateDbContext();
            var cleanup = new RedundantIndexCleanupHandler(paths, NullLogger<RedundantIndexCleanupHandler>.Instance);
            Assert.AreEqual(0L, (await cleanup.EstimateAsync(default, default)).CandidateCount);

            // Replay legacy names on the current schema. The last four are intentional non-duplicates.
            await platform.Database.ExecuteSqlRawAsync("""
                CREATE UNIQUE INDEX IF NOT EXISTS idx_room_messages_message_id ON room_messages(message_id);
                CREATE INDEX IF NOT EXISTS idx_room_messages_workspace_room_time ON room_messages(workspace_id, room_id, created_at);
                CREATE UNIQUE INDEX IF NOT EXISTS idx_message_deliveries_delivery_id ON message_deliveries(delivery_id);
                CREATE INDEX IF NOT EXISTS idx_message_deliveries_message_id ON message_deliveries(message_id);
                CREATE INDEX IF NOT EXISTS idx_message_deliveries_endpoint_status ON message_deliveries(workspace_id, target_kind, target_id, status);
                CREATE INDEX IF NOT EXISTS idx_message_deliveries_mode_status ON message_deliveries(workspace_id, target_kind, target_id, handling_mode, status);
                CREATE INDEX IF NOT EXISTS idx_message_deliveries_claim ON message_deliveries(workspace_id, target_kind, target_id, status, available_at, priority, created_at);
                CREATE INDEX IF NOT EXISTS idx_message_deliveries_room_time ON message_deliveries(workspace_id, room_id, created_at);
                CREATE INDEX IF NOT EXISTS idx_message_deliveries_lease_until ON message_deliveries(lease_until);
                CREATE UNIQUE INDEX IF NOT EXISTS idx_room_participants_participant_id ON room_participants(participant_id);
                CREATE UNIQUE INDEX IF NOT EXISTS idx_room_participants_endpoint ON room_participants(workspace_id, room_id, kind, endpoint_id);
                CREATE UNIQUE INDEX ix_ce_seq ON conversation_events(conversation_id, sequence);
                CREATE UNIQUE INDEX ix_ce_eid ON conversation_events(event_id);
                CREATE INDEX ix_ce_turn ON conversation_events(turn_id, type);
                CREATE INDEX ix_retention_committed ON conversation_events(committed_at);
                CREATE INDEX ix_prune_activity ON runtime_activity(started_at_utc);
                CREATE INDEX ix_retention_metric ON telemetry_metric_events(occurred_at_utc);
                CREATE INDEX ix_prune_layer ON context_layer_metric_events(occurred_at_utc);
                CREATE INDEX ix_prune_desc ON runtime_activity(started_at_utc DESC);
                CREATE INDEX ix_prune_filtered ON runtime_activity(started_at_utc) WHERE status='failed';
                CREATE INDEX ix_prune_case ON runtime_activity(started_at_utc COLLATE NOCASE);
                CREATE INDEX ix_prune_expr ON runtime_activity(lower(started_at_utc));
                """);
            await memory.Database.ExecuteSqlRawAsync("""
                CREATE INDEX IF NOT EXISTS IX_Libraries_Workspace ON Libraries(WorkspaceId);
                CREATE INDEX IF NOT EXISTS IX_Libraries_Workspace_Agent ON Libraries(WorkspaceId, AgentId);
                CREATE INDEX IF NOT EXISTS IX_Books_Library_UpdatedAt ON Books(LibraryId, UpdatedAt DESC);
                CREATE INDEX IF NOT EXISTS IX_Books_Status ON Books(Status, UpdatedAt DESC);
                CREATE INDEX IF NOT EXISTS IX_Chapters_Book_Order ON Chapters(BookId, ChapterOrder);
                CREATE INDEX IF NOT EXISTS IX_Chapters_Book_Status_Order ON Chapters(BookId, Status, ChapterOrder);
                CREATE INDEX IF NOT EXISTS IX_Chapters_SupersededBy ON Chapters(SupersededByChapterId);
                CREATE INDEX IF NOT EXISTS IX_ChapterRelations_Source ON ChapterRelations(SourceChapterId);
                CREATE INDEX IF NOT EXISTS IX_ChapterRelations_Target ON ChapterRelations(TargetChapterId);
                CREATE INDEX IF NOT EXISTS IX_SourceReferences_Owner ON SourceReferences(OwnerType, OwnerId);
                CREATE INDEX IF NOT EXISTS IX_SourceReferences_Workspace ON SourceReferences(WorkspaceId, TargetType, TargetId);
                CREATE INDEX IF NOT EXISTS IX_MemoryTreeNodes_WS_Lib ON MemoryTreeNodes(WorkspaceId, LibraryId);
                CREATE INDEX IF NOT EXISTS IX_MemoryTreeNodes_Parent ON MemoryTreeNodes(ParentNodeId);
                CREATE INDEX IF NOT EXISTS IX_MemorySpaces_Workspace_Agent_Status ON MemorySpaces(WorkspaceId, AgentId, Status);
                CREATE INDEX IF NOT EXISTS IX_MemoryFacts_Space_Status ON MemoryFacts(WorkspaceId, AgentId, MemorySpaceId, Status);
                CREATE INDEX IF NOT EXISTS IX_MemoryFacts_Type_Status ON MemoryFacts(WorkspaceId, AgentId, FactType, Status);
                CREATE INDEX IF NOT EXISTS IX_MemoryFacts_SupersededBy ON MemoryFacts(WorkspaceId, AgentId, SupersededByFactId);
                CREATE INDEX IF NOT EXISTS IX_MemoryFactEvidence_Fact ON MemoryFactEvidence(WorkspaceId, AgentId, FactId);
                CREATE INDEX IF NOT EXISTS IX_MemoryFactEvidence_Source ON MemoryFactEvidence(WorkspaceId, AgentId, SourceType, SourceId);
                CREATE INDEX IF NOT EXISTS IX_MemoryFactEvidence_Hash ON MemoryFactEvidence(WorkspaceId, AgentId, EvidenceHash);
                CREATE INDEX IF NOT EXISTS IX_MemoryFactContexts_Fact ON MemoryFactContexts(WorkspaceId, AgentId, FactId);
                CREATE INDEX IF NOT EXISTS IX_MemoryFactContexts_Hash ON MemoryFactContexts(WorkspaceId, AgentId, ContextHash);
                CREATE INDEX IF NOT EXISTS IX_MemoryFactFreshness_Fact ON MemoryFactFreshness(WorkspaceId, AgentId, FactId);
                CREATE INDEX IF NOT EXISTS IX_MemoryFactEntityMentions_Entity ON MemoryFactEntityMentions(WorkspaceId, AgentId, EntityKey);
                CREATE INDEX IF NOT EXISTS IX_MemoryFactEntityMentions_Fact ON MemoryFactEntityMentions(WorkspaceId, AgentId, FactId);
                CREATE INDEX IF NOT EXISTS IX_MemoryFactAssociations_Source ON MemoryFactAssociations(WorkspaceId, AgentId, SourceKind, SourceKey);
                CREATE INDEX IF NOT EXISTS IX_MemoryFactAssociations_Target ON MemoryFactAssociations(WorkspaceId, AgentId, TargetKind, TargetKey);
                CREATE INDEX IF NOT EXISTS IX_MemoryFactAssociations_Fact ON MemoryFactAssociations(WorkspaceId, AgentId, FactId);
                CREATE INDEX IF NOT EXISTS IX_MemoryFactRevisions_Fact_CreatedAt ON MemoryFactRevisions(WorkspaceId, AgentId, FactId, CreatedAt);
                """);

            var before = await CountAsync(platform) + await CountAsync(memory);
            var estimate = await cleanup.EstimateAsync(default, default);
            Assert.AreEqual(47L, estimate.CandidateCount, string.Join(", ", estimate.PreviewItems));
            Assert.AreEqual(47L, (await cleanup.ExecuteRoundAsync(default, default)).ProcessedCount);
            await MessageFabricSchemaBootstrapper.EnsureCreatedAsync(platform);
            await MemoryDatabaseRegistration.EnsureInitializedAsync(provider);
            var after = await CountAsync(platform) + await CountAsync(memory);
            Console.WriteLine($"Indexes before={before} after={after}");
            Assert.AreEqual(before - 47, after);
            Assert.AreEqual(0L, (await cleanup.EstimateAsync(default, default)).CandidateCount);
            Assert.AreEqual(4, await platform.Database.SqlQueryRaw<int>(
                "SELECT COUNT(*) AS Value FROM sqlite_schema WHERE name GLOB 'ix_prune_*'").SingleAsync());
            await platform.Database.OpenConnectionAsync();
            await using var cmd = platform.Database.GetDbConnection().CreateCommand();
            cmd.CommandText = "EXPLAIN QUERY PLAN SELECT * FROM room_messages WHERE message_id='probe'";
            await using var reader = await cmd.ExecuteReaderAsync();
            Assert.IsTrue(await reader.ReadAsync());
            StringAssert.Contains(reader.GetString(3), "IX_room_messages_message_id");
        }
        finally { root.Delete(recursive: true); }
    }

    private static Task<int> CountAsync(DbContext db) =>
        db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM sqlite_schema WHERE type='index'").SingleAsync();
}
