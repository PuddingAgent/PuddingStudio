using Microsoft.EntityFrameworkCore;
using PuddingCode.Pipelines;
using PuddingPipelineDsl;
using PuddingPipelineRouting;
using PuddingPlatform.Data;
using System.Data.Common;
using System.Text.Json;

namespace PuddingPlatform.Services.Pipelines;

internal static class PipelineNodeIds
{
    internal const string Error = "节点 ID 只能包含英文字母、数字、短横线和下划线。";

    internal static bool IsValid(string? id) =>
        !string.IsNullOrEmpty(id) && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    internal static void Validate(PipelineGraphDocument graph)
    {
        if (graph.Nodes.Any(n => !IsValid(n.NodeId))) throw new InvalidOperationException(Error);
    }
}

internal sealed class PipelineDefinitionStore(IDbContextFactory<PlatformDbContext> dbFactory)
{
    internal async Task<TaskPipelineDefinitionRecord?> GetDefinitionAsync(
        string workspaceId,
        string graphId,
        CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var conn = await TaskPipelineStore.OpenAsync(db, ct);
        return await ReadDefinitionAsync(conn, null, workspaceId, graphId, ct);
    }

    internal static IEnumerable<TaskPipelineDefinitionRecord> Playbooks(string workspace)
        => CollaborationPlaybooks.ForWorkspace(workspace).Select(doc => new TaskPipelineDefinitionRecord
        {
            GraphId = doc.GraphId, WorkspaceId = workspace, Title = doc.Title, Objective = doc.Objective,
            RevisionId = doc.GraphId + "-v1", CurrentRevision = 1,
            DefinitionJson = PipelineDslJson.Serialize(doc), Document = doc
        });

    internal static async Task<TaskPipelineDefinitionRecord?> ReadDefinitionAsync(
        DbConnection conn, DbTransaction? tx, string workspaceId, string graphId, CancellationToken ct)
    {
        if (CollaborationPlaybooks.Contains(graphId))
            return Playbooks(workspaceId).Single(d => d.GraphId == graphId);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT graph_id, workspace_id, title, objective, current_revision, revision_id,
                   definition_json, created_by, created_at, updated_at
            FROM pipeline_definitions
            WHERE workspace_id = $ws AND graph_id = $gid;
            """;
        TaskPipelineStore.AddParam(cmd, "$ws", workspaceId);
        TaskPipelineStore.AddParam(cmd, "$gid", graphId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadDefinition(reader) : null;
    }

    internal async Task<TaskPipelineDefinitionRecord> SaveDefinitionFromDslAsync(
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
        if (CollaborationPlaybooks.Contains(doc.GraphId))
            throw new InvalidOperationException("请另存为新工作流，保留内置协作剧本。");
        if (doc.GraphId == SingleGraph) throw new InvalidOperationException("平台单卡模板不可编辑。");
        var json = PipelineDslJson.Serialize(doc);
        var now = DateTimeOffset.UtcNow;
        var nowMs = now.ToUnixTimeMilliseconds();

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var conn = await TaskPipelineStore.OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        int existingRev = 0;
        long createdAtMs = nowMs;
        await using (var check = conn.CreateCommand())
        {
            check.Transaction = tx;
            check.CommandText = "SELECT current_revision, created_at FROM pipeline_definitions WHERE workspace_id = $ws AND graph_id = $gid;";
            TaskPipelineStore.AddParam(check, "$ws", request.WorkspaceId);
            TaskPipelineStore.AddParam(check, "$gid", doc.GraphId);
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
            TaskPipelineStore.AddParam(maxRevCmd, "$ws", request.WorkspaceId);
            TaskPipelineStore.AddParam(maxRevCmd, "$gid", doc.GraphId);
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
            TaskPipelineStore.AddParam(upsert, "$gid", doc.GraphId);
            TaskPipelineStore.AddParam(upsert, "$ws", request.WorkspaceId);
            TaskPipelineStore.AddParam(upsert, "$title", doc.Title);
            TaskPipelineStore.AddParam(upsert, "$obj", doc.Objective);
            TaskPipelineStore.AddParam(upsert, "$rev", nextRev);
            TaskPipelineStore.AddParam(upsert, "$revId", revId);
            TaskPipelineStore.AddParam(upsert, "$json", json);
            TaskPipelineStore.AddParam(upsert, "$by", request.Actor);
            TaskPipelineStore.AddParam(upsert, "$cat", createdAtMs);
            TaskPipelineStore.AddParam(upsert, "$uat", nowMs);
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
            TaskPipelineStore.AddParam(insertRev, "$revId", revId);
            TaskPipelineStore.AddParam(insertRev, "$ws", request.WorkspaceId);
            TaskPipelineStore.AddParam(insertRev, "$gid", doc.GraphId);
            TaskPipelineStore.AddParam(insertRev, "$rev", nextRev);
            TaskPipelineStore.AddParam(insertRev, "$json", json);
            TaskPipelineStore.AddParam(insertRev, "$by", request.Actor);
            TaskPipelineStore.AddParam(insertRev, "$cat", nowMs);
            await insertRev.ExecuteNonQueryAsync(ct);
        }

        // 同步注册定义内声明的触发器
        foreach (var trigger in doc.Triggers)
        {
            await PipelineTriggerStore.UpsertTriggerInternalAsync(conn, tx, new TaskPipelineTriggerRecord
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

    internal async Task<bool> DeleteDefinitionAsync(
        string workspaceId,
        string graphId,
        CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var conn = await TaskPipelineStore.OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var deleted = await TaskPipelineStore.ExecAsync(conn, tx,
            "DELETE FROM pipeline_definitions WHERE workspace_id = $ws AND graph_id = $gid;",
            ct, ("$ws", workspaceId), ("$gid", graphId));
        await tx.CommitAsync(ct);
        return deleted > 0;
    }

    internal static TaskPipelineDefinitionRecord ReadDefinition(DbDataReader r)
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
    // Older definitions named the successful exit "completed" even on typed operator nodes.
    // Expand only stored definitions. Explicit sourcePort and newly submitted DSL remain strict.
    internal static PipelineGraphDocument ReadStoredGraph(string json)
    {
        var graph = JsonSerializer.Deserialize<PipelineGraphDocument>(json, PipelineDslJson.Options)!;
        var nodes = graph.Nodes.ToDictionary(n => n.NodeId, StringComparer.Ordinal);
        var ids = graph.Edges.Select(e => e.EdgeId).ToHashSet(StringComparer.Ordinal);
        var edges = new List<PipelineEdgeSpec>();
        foreach (var edge in graph.Edges)
        {
            if (edge.SourcePort is not null || edge.EffectiveSourcePort != "completed" || !nodes.TryGetValue(edge.FromNodeId, out var node))
            {
                edges.Add(edge);
                continue;
            }
            var legal = PipelinePortCatalog.GetOutputPorts(node.Kind, node.Config);
            if (legal.Any(p => p.Id == "completed"))
            {
                edges.Add(edge);
                continue;
            }
            var expected = node.Config.GetValueOrDefault("expectedChoice");
            var selected = node.Kind.ToLowerInvariant() switch
            {
                "classifier" when !string.IsNullOrWhiteSpace(expected) => [PipelineOperatorOutput.Classifier(node.Config,expected).FiredPort],
                "classifier" => legal.Select(p => p.Id).Where(id => id != "failed").ToArray(),
                "judge" or "condition" => ["true"],
                "scorer" => ["pass"],
                "counter" => ["withinLimit"],
                _ => new[] { "completed" }
            };
            for (var index = 0; index < selected.Length; index++)
            {
                var id = edge.EdgeId;
                if (index > 0)
                {
                    id += "_port" + index;
                    while (!ids.Add(id)) id += "_";
                }
                edges.Add(edge with { EdgeId = id, SourcePort = selected[index] });
            }
        }
        return graph with { Edges = edges };
    }
    internal const string SingleGraph = "authoritative-single";
}
