using Microsoft.Data.Sqlite;
using PuddingPlatform.Services.StorageManagement;
using PuddingCodeIndex.Contracts;

namespace PuddingHost.Storage;

/// <summary>
/// 旧 /databases 分析器与派生清理目标共享的只读 SQLite 查询（全部来自内置白名单）。
/// </summary>
internal static class StorageMaintenanceQueries
{
    internal sealed record CodeIndexScopeCandidate(
        string WorkspaceId,
        string ProjectId,
        string DisplayName,
        long ArtifactRows,
        string? CoveringProjectId = null)
    {
        public bool IsIndexing(ICodeIndexScheduler scheduler) =>
            scheduler.IsIndexing(WorkspaceId, ProjectId)
            || (CoveringProjectId is not null && scheduler.IsIndexing(WorkspaceId, CoveringProjectId));
    }

    internal static readonly string[] CodeIndexArtifactTables =
    [
        "CodeReferences",
        "CodeRelations",
        "CodeSymbols",
        "CodeFiles",
        "CodeIndexRuns",
    ];

    // Only names issued by our previous bootstrappers are eligible. Do not drop
    // arbitrary equivalent indexes: a client may refer to their names via INDEXED BY.
    private static readonly HashSet<string> LegacyIndexes = new(StringComparer.OrdinalIgnoreCase)
    {
        "ix_ce_seq", "ix_ce_eid", "ix_ce_turn",
        "IX_Libraries_Workspace",
        "IX_Libraries_Workspace_Agent",
        "IX_Books_Library_UpdatedAt",
        "IX_Books_Status",
        "IX_Chapters_Book_Order",
        "IX_Chapters_Book_Status_Order",
        "IX_Chapters_SupersededBy",
        "IX_ChapterRelations_Source",
        "IX_ChapterRelations_Target",
        "IX_SourceReferences_Owner",
        "IX_SourceReferences_Workspace",
        "IX_MemoryTreeNodes_WS_Lib",
        "IX_MemoryTreeNodes_Parent",
        "IX_MemorySpaces_Workspace_Agent_Status",
        "IX_MemoryFacts_Space_Status",
        "IX_MemoryFacts_Type_Status",
        "IX_MemoryFacts_SupersededBy",
        "IX_MemoryFactEvidence_Fact",
        "IX_MemoryFactEvidence_Source",
        "IX_MemoryFactEvidence_Hash",
        "IX_MemoryFactContexts_Fact",
        "IX_MemoryFactContexts_Hash",
        "IX_MemoryFactFreshness_Fact",
        "IX_MemoryFactEntityMentions_Entity",
        "IX_MemoryFactEntityMentions_Fact",
        "IX_MemoryFactAssociations_Source",
        "IX_MemoryFactAssociations_Target",
        "IX_MemoryFactAssociations_Fact",
        "IX_MemoryFactRevisions_Fact_CreatedAt",
        "IX_SessionChunkVectors_Workspace_Session_Seq",
        "UX_SessionChunkVectors_Message_Seq",
        "idx_room_messages_message_id",
        "idx_room_messages_workspace_room_time",
        "idx_message_deliveries_delivery_id",
        "idx_message_deliveries_message_id",
        "idx_message_deliveries_endpoint_status",
        "idx_message_deliveries_mode_status",
        "idx_message_deliveries_claim",
        "idx_message_deliveries_room_time",
        "idx_message_deliveries_lease_until",
        "idx_room_participants_participant_id",
        "idx_room_participants_endpoint",
    };

    public static async Task<SqliteConnection> OpenConnectionAsync(
        string databasePath, bool readOnly, CancellationToken ct)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite,
            Cache = SqliteCacheMode.Shared,
            Pooling = false,
        };
        var connection = new SqliteConnection(builder.ToString());
        await connection.OpenAsync(ct);
        await using var busy = connection.CreateCommand();
        busy.CommandText = "PRAGMA busy_timeout=15000";
        await busy.ExecuteNonQueryAsync(ct);
        return connection;
    }

    public static async Task<bool> TableExistsAsync(
        SqliteConnection connection, string tableName, CancellationToken ct,
        SqliteTransaction? transaction = null)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=$name";
        command.Parameters.AddWithValue("$name", tableName);
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct)) > 0;
    }

    public static async Task<long> ExecuteScalarLongAsync(
        SqliteConnection connection, string sql, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 30;
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct));
    }

    public static async Task<CodeIndexScopeCandidate[]> FindObsoleteCodeIndexScopesAsync(
        string databasePath, DateTimeOffset now, CancellationToken ct)
    {
        if (!File.Exists(databasePath))
            return [];

        var staleBefore = now.Subtract(TimeSpan.FromHours(24)).ToString("O");
        await using var connection = await OpenConnectionAsync(databasePath, readOnly: true, ct);
        if (!await TableExistsAsync(connection, "CodeProjects", ct))
            return [];

        await using var command = connection.CreateCommand();
        // U3-G1: 'Registering' means "one run is still owed" (a cancelled/interrupted run leaves the row
        // in that state forever) - it is NOT "obsolete/redundant". Listing it as deletable let a merely
        // interrupted scope be DELETEd together with all of its index rows. Only this one predicate
        // changed; the 'Covered' / 'Removed' / 'Failed' semantics are untouched.
        command.CommandText = """
            SELECT WorkspaceId, ProjectId, COALESCE(DisplayName, ProjectPath, ProjectId)
            FROM CodeProjects
            WHERE ScopeState IN ('Covered', 'Removed')
               OR (
                    ScopeState IS NULL
                    AND Status IN ('Removed', 'Failed')
                    AND COALESCE(UpdatedAtUtc, AddedAtUtc, '') < $staleBefore
               )
            ORDER BY WorkspaceId, ProjectId
            """;
        command.Parameters.AddWithValue("$staleBefore", staleBefore);
        var candidates = new List<CodeIndexScopeCandidate>();
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                candidates.Add(new CodeIndexScopeCandidate(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    ArtifactRows: 0));
            }
        }

        candidates.AddRange(await FindCoveredSubprojectsAsync(connection, null, ct));
        for (var i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            long rows = 0;
            foreach (var table in CodeIndexArtifactTables)
            {
                if (!await TableExistsAsync(connection, table, ct))
                    continue;
                await using var countCommand = connection.CreateCommand();
                countCommand.CommandText =
                    $"SELECT COUNT(*) FROM {QuoteIdentifier(table)} " +
                    "WHERE WorkspaceId = $workspaceId AND ProjectId = $projectId";
                countCommand.Parameters.AddWithValue("$workspaceId", candidate.WorkspaceId);
                countCommand.Parameters.AddWithValue("$projectId", candidate.ProjectId);
                countCommand.CommandTimeout = 60;
                rows += Convert.ToInt64(await countCommand.ExecuteScalarAsync(ct));
            }

            candidates[i] = candidate with { ArtifactRows = rows };
        }

        return [.. candidates];
    }

    // 仅供人工预览和同一写事务内的复核使用。目录包含不足以证明父工程索引覆盖了子工程。
    internal static async Task<List<CodeIndexScopeCandidate>> FindCoveredSubprojectsAsync(
        SqliteConnection connection, SqliteTransaction? transaction, CancellationToken ct,
        CodeIndexScopeCandidate? recheck = null)
    {
        await using var query = connection.CreateCommand();
        query.Transaction = transaction;
        query.CommandText = "SELECT COUNT(*) FROM pragma_table_info('CodeFiles') WHERE name='FilePath'";
        if (Convert.ToInt64(await query.ExecuteScalarAsync(ct)) != 1)
            return [];

        query.CommandText = """
            SELECT child.WorkspaceId, child.ProjectId, COALESCE(child.DisplayName, child.ProjectPath),
                   child.ProjectPath, parent.ProjectId, parent.ProjectPath
            FROM CodeProjects child
            JOIN CodeProjects parent ON parent.WorkspaceId = child.WorkspaceId AND parent.ProjectId <> child.ProjectId
            WHERE child.Status = 'Active' AND child.ScopeState IS NULL
              AND (child.Source IS NULL OR child.Source = 'Auto')
              AND parent.Status = 'Active' AND (parent.ScopeState IS NULL OR parent.ScopeState = 'Active')
              AND child.ProjectPath IS NOT NULL AND parent.ProjectPath IS NOT NULL
              AND ($workspace IS NULL OR (child.WorkspaceId = $workspace AND child.ProjectId = $child AND parent.ProjectId = $parent))
            ORDER BY length(parent.ProjectPath), parent.ProjectId
            """;
        query.Parameters.AddWithValue("$workspace", (object?)recheck?.WorkspaceId ?? DBNull.Value);
        query.Parameters.AddWithValue("$child", (object?)recheck?.ProjectId ?? DBNull.Value);
        query.Parameters.AddWithValue("$parent", (object?)recheck?.CoveringProjectId ?? DBNull.Value);
        var pairs = new List<(CodeIndexScopeCandidate Candidate, string Root)>();
        await using (var reader = await query.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                var child = reader.GetString(3);
                if (IsDescendant(reader.GetString(5), child))
                    pairs.Add((new(reader.GetString(0), reader.GetString(1), reader.GetString(2), 0, reader.GetString(4)), child));
            }
        }

        var covered = new List<CodeIndexScopeCandidate>();
        var seen = new HashSet<(string, string)>();
        foreach (var (candidate, root) in pairs)
        {
            var key = (candidate.WorkspaceId, candidate.ProjectId);
            if (seen.Contains(key)) continue;
            query.Parameters.Clear();
            query.CommandText = """
                SELECT c.FilePath, p.FilePath FROM CodeFiles c
                LEFT JOIN CodeFiles p ON p.WorkspaceId = c.WorkspaceId AND p.ProjectId = $parent AND p.FilePath = c.FilePath
                WHERE c.WorkspaceId = $workspace AND c.ProjectId = $child
                """;
            query.Parameters.AddWithValue("$workspace", candidate.WorkspaceId);
            query.Parameters.AddWithValue("$child", candidate.ProjectId);
            query.Parameters.AddWithValue("$parent", candidate.CoveringProjectId);
            await using var files = await query.ExecuteReaderAsync(ct);
            var complete = files.HasRows;
            while (await files.ReadAsync(ct))
            {
                if (files.IsDBNull(1) || !IsDescendant(root, files.GetString(0)))
                {
                    complete = false;
                    break;
                }
            }
            if (complete && seen.Add(key)) covered.Add(candidate);
        }
        return covered;
    }

    private static bool IsDescendant(string parent, string child)
    {
        if (!Path.IsPathFullyQualified(parent) || !Path.IsPathFullyQualified(child)) return false;
        try
        {
            var relative = Path.GetRelativePath(parent, child);
            return !Path.IsPathRooted(relative) && relative is not ("." or "..")
                && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    public static async Task<string[]> FindRedundantIndexesAsync(string databasePath, CancellationToken ct)
    {
        if (!File.Exists(databasePath)) return [];
        await using var connection = await OpenConnectionAsync(databasePath, readOnly: true, ct);
        return await FindRedundantIndexesAsync(connection, null, ct);
    }

    // Compare every key column (including order, direction and collation). Autoindexes,
    // expressions and partial indexes are never deletion candidates or substitutes.
    internal static async Task<string[]> FindRedundantIndexesAsync(
        SqliteConnection connection, SqliteTransaction? transaction, CancellationToken ct)
    {
        var protectedNames = StorageDataClassCatalog.Definitions.SelectMany(d => d.RetentionIndexes)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT t.name, i.name, i."unique", x.name, x."desc", x.coll
            FROM sqlite_schema t
            JOIN pragma_index_list(t.name) i
            JOIN pragma_index_xinfo(i.name) x
            WHERE t.type='table' AND i.origin='c' AND i.partial=0 AND x."key"=1
            ORDER BY t.name, i.name, x.seqno
            """;
        var indexes = new Dictionary<string, IndexKeys>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var name = reader.GetString(1);
            if (!indexes.TryGetValue(name, out var index))
                indexes[name] = index = new IndexKeys(reader.GetString(0), reader.GetBoolean(2));
            index.Columns.Add((reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetBoolean(4), reader.GetString(5)));
        }

        var redundant = new List<string>();
        foreach (var (name, index) in indexes)
        {
            if (protectedNames.Contains(name) || index.Columns.Any(c => c.Name is null)) continue;
            var retention = name.StartsWith("ix_prune_", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("ix_retention_", StringComparison.OrdinalIgnoreCase);
            if (!LegacyIndexes.Contains(name) && !retention) continue;

            var canonical = $"IX_{index.Table}_{string.Join("_", index.Columns.Select(c => c.Name))}";
            if (!name.Equals(canonical, StringComparison.OrdinalIgnoreCase)
                && indexes.TryGetValue(canonical, out var replacement)
                && replacement.Table == index.Table && replacement.Unique == index.Unique
                && replacement.Columns.SequenceEqual(index.Columns))
                redundant.Add(name);
        }
        return [.. redundant];
    }

    private sealed record IndexKeys(string Table, bool Unique)
    {
        public List<(string? Name, bool Descending, string Collation)> Columns { get; } = [];
    }

    public static string QuoteIdentifier(string identifier)
        => $"\"{identifier.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
}
