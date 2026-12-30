using System.Data.Common;
using PuddingCode.Pipelines;
using PuddingPipelineDsl;

namespace PuddingPlatform.Services.Pipelines;

public sealed partial class SqliteTaskPipelineService
{
    // ─── Definitions & Templates ──────────────────────────────────────────

    public async Task<IReadOnlyList<TaskPipelineDefinitionRecord>> ListDefinitionsAsync(
        string workspaceId,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        var list = new List<TaskPipelineDefinitionRecord>();

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT graph_id, workspace_id, title, objective, current_revision, revision_id,
                   definition_json, created_by, created_at, updated_at
            FROM pipeline_definitions
            WHERE workspace_id = $ws
            ORDER BY updated_at DESC;
            """;
        AddParam(cmd, "$ws", workspaceId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            list.Add(ReadDefinition(reader));
        if (_gates?.CurrentValue.Cards.Any(c => c.WorkspaceId == workspaceId && c.Workflow != null) == true)
            list.Add(Template(workspaceId));

        return list;
    }

    public async Task<TaskPipelineDefinitionRecord?> GetDefinitionAsync(
        string workspaceId,
        string graphId,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        return await ReadDefinitionAsync(conn, null, workspaceId, graphId, ct);
    }

    private static async Task<TaskPipelineDefinitionRecord?> ReadDefinitionAsync(
        DbConnection conn, DbTransaction? tx, string workspaceId, string graphId, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT graph_id, workspace_id, title, objective, current_revision, revision_id,
                   definition_json, created_by, created_at, updated_at
            FROM pipeline_definitions
            WHERE workspace_id = $ws AND graph_id = $gid;
            """;
        AddParam(cmd, "$ws", workspaceId);
        AddParam(cmd, "$gid", graphId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadDefinition(reader) : null;
    }

    public async Task<TaskPipelineDefinitionRecord> SaveDefinitionFromDslAsync(
        SavePipelineDslRequest request,
        CancellationToken ct = default)
    {
        var compiled = DeclarativeJsPipelineCompiler.Compile(request.Source, request.Language);
        if (!compiled.Success || compiled.Document is null || compiled.NormalizedJson is null)
            throw new InvalidOperationException("工作流定义校验失败：" + string.Join("；", compiled.Errors));

        var doc = compiled.Document with { WorkspaceId = request.WorkspaceId };
        PipelineNodeIds.Validate(doc);
        if (doc.Nodes.Any(n => n.ExecutorPool != null))
            throw new InvalidOperationException("施工队节点请通过任务的受控验收模板启动。");
        if (doc.GraphId == SingleGraph) throw new InvalidOperationException("平台单卡模板不可编辑。");
        var json = PipelineDslJson.Serialize(doc);
        var now = DateTimeOffset.UtcNow;
        var nowMs = now.ToUnixTimeMilliseconds();

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        int existingRev = 0;
        long createdAtMs = nowMs;
        await using (var check = conn.CreateCommand())
        {
            check.Transaction = tx;
            check.CommandText = "SELECT current_revision, created_at FROM pipeline_definitions WHERE workspace_id = $ws AND graph_id = $gid;";
            AddParam(check, "$ws", request.WorkspaceId);
            AddParam(check, "$gid", doc.GraphId);
            await using var reader = await check.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                existingRev = reader.GetInt32(0);
                createdAtMs = reader.GetInt64(1);
            }
        }

        if (request.ExpectedCurrentRevision.HasValue && request.ExpectedCurrentRevision.Value != existingRev)
        {
            throw new InvalidOperationException(
                $"Revision conflict for pipeline '{doc.GraphId}': expected {request.ExpectedCurrentRevision.Value}, actual {existingRev}.");
        }

        // 防止删除定义后再用同名 graphId 新建时与历史 revisions 表的 (workspace_id, graph_id, revision) 唯一键冲突
        int maxHistoricalRev = existingRev;
        await using (var maxRevCmd = conn.CreateCommand())
        {
            maxRevCmd.Transaction = tx;
            maxRevCmd.CommandText = "SELECT COALESCE(MAX(revision), 0) FROM pipeline_definition_revisions WHERE workspace_id = $ws AND graph_id = $gid;";
            AddParam(maxRevCmd, "$ws", request.WorkspaceId);
            AddParam(maxRevCmd, "$gid", doc.GraphId);
            var scalar = await maxRevCmd.ExecuteScalarAsync(ct);
            if (scalar is not null && scalar != DBNull.Value)
                maxHistoricalRev = Math.Max(maxHistoricalRev, Convert.ToInt32(scalar));
        }

        var nextRev = maxHistoricalRev + 1;
        var revId = $"prev_{doc.GraphId}_r{nextRev}_{Guid.NewGuid():N}"[..Math.Min(64, 32 + doc.GraphId.Length)];

        await using (var upsert = conn.CreateCommand())
        {
            upsert.Transaction = tx;
            upsert.CommandText = """
                INSERT INTO pipeline_definitions (
                    graph_id, workspace_id, title, objective, current_revision, revision_id,
                    definition_json, created_by, created_at, updated_at)
                VALUES ($gid, $ws, $title, $obj, $rev, $revId, $json, $by, $cat, $uat)
                ON CONFLICT(workspace_id, graph_id) DO UPDATE SET
                    title = excluded.title,
                    objective = excluded.objective,
                    current_revision = excluded.current_revision,
                    revision_id = excluded.revision_id,
                    definition_json = excluded.definition_json,
                    updated_at = excluded.updated_at;
                """;
            AddParam(upsert, "$gid", doc.GraphId);
            AddParam(upsert, "$ws", request.WorkspaceId);
            AddParam(upsert, "$title", doc.Title);
            AddParam(upsert, "$obj", doc.Objective);
            AddParam(upsert, "$rev", nextRev);
            AddParam(upsert, "$revId", revId);
            AddParam(upsert, "$json", json);
            AddParam(upsert, "$by", request.Actor);
            AddParam(upsert, "$cat", createdAtMs);
            AddParam(upsert, "$uat", nowMs);
            await upsert.ExecuteNonQueryAsync(ct);
        }

        await using (var insertRev = conn.CreateCommand())
        {
            insertRev.Transaction = tx;
            insertRev.CommandText = """
                INSERT INTO pipeline_definition_revisions (
                    revision_id, workspace_id, graph_id, revision, definition_json, created_by, created_at)
                VALUES ($revId, $ws, $gid, $rev, $json, $by, $cat);
                """;
            AddParam(insertRev, "$revId", revId);
            AddParam(insertRev, "$ws", request.WorkspaceId);
            AddParam(insertRev, "$gid", doc.GraphId);
            AddParam(insertRev, "$rev", nextRev);
            AddParam(insertRev, "$json", json);
            AddParam(insertRev, "$by", request.Actor);
            AddParam(insertRev, "$cat", nowMs);
            await insertRev.ExecuteNonQueryAsync(ct);
        }

        // 同步注册定义内声明的触发器
        foreach (var trigger in doc.Triggers)
        {
            await UpsertTriggerInternalAsync(conn, tx, new TaskPipelineTriggerRecord
            {
                TriggerId = trigger.TriggerId,
                WorkspaceId = request.WorkspaceId,
                GraphId = doc.GraphId,
                SourceKind = trigger.SourceKind,
                SourceAdapter = trigger.SourceAdapter,
                EventType = trigger.EventType,
                Filter = trigger.Filter,
                Enabled = trigger.Enabled,
                UpdatedAtUtc = now
            }, ct);
        }

        await tx.CommitAsync(ct);

        return new TaskPipelineDefinitionRecord
        {
            GraphId = doc.GraphId,
            WorkspaceId = request.WorkspaceId,
            Title = doc.Title,
            Objective = doc.Objective,
            CurrentRevision = nextRev,
            RevisionId = revId,
            DefinitionJson = json,
            DefinitionYaml = PipelineYamlConverter.ToYaml(doc),
            Document = doc,
            CreatedBy = request.Actor,
            CreatedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(createdAtMs),
            UpdatedAtUtc = now
        };
    }

    public async Task<bool> DeleteDefinitionAsync(
        string workspaceId,
        string graphId,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var deleted = await ExecAsync(conn, tx,
            "DELETE FROM pipeline_definitions WHERE workspace_id = $ws AND graph_id = $gid;",
            ct, ("$ws", workspaceId), ("$gid", graphId));
        await tx.CommitAsync(ct);
        return deleted > 0;
    }

    public Task<TaskPipelineDefinitionRecord> SeedIssueToCommitTemplateAsync(
        string workspaceId,
        string actor = "system",
        CancellationToken ct = default)
    {
        var doc = WithIssueInputMappings(PipelineBuiltinTemplates.CreateIssueToCommitTemplate(workspaceId));
        return SaveDefinitionFromDslAsync(new SavePipelineDslRequest
        {
            WorkspaceId = workspaceId,
            Source = PipelineDslJson.Serialize(doc),
            Language = "json",
            Actor = actor
        }, ct);
    }

    public Task<TaskPipelineDefinitionRecord> SeedMainAgentDirectTemplateAsync(
        string workspaceId,
        string actor = "system",
        CancellationToken ct = default)
    {
        var doc = PipelineBuiltinTemplates.CreateMainAgentDirectTemplate(workspaceId);
        return SaveDefinitionFromDslAsync(new SavePipelineDslRequest
        {
            WorkspaceId = workspaceId,
            Source = PipelineDslJson.Serialize(doc),
            Language = "json",
            Actor = actor
        }, ct);
    }

    private static TaskPipelineDefinitionRecord ReadDefinition(DbDataReader r)
    {
        var json = r.GetString(6);
        var doc = ReadStoredGraph(json);
        return new TaskPipelineDefinitionRecord
        {
            GraphId = r.GetString(0),
            WorkspaceId = r.GetString(1),
            Title = r.GetString(2),
            Objective = r.GetString(3),
            CurrentRevision = r.GetInt32(4),
            RevisionId = r.GetString(5),
            DefinitionJson = json,
            DefinitionYaml = PipelineYamlConverter.ToYaml(doc),
            Document = doc,
            CreatedBy = r.GetString(7),
            CreatedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(8)),
            UpdatedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(9))
        };
    }
}
