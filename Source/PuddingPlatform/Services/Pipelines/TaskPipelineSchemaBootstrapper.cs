using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PuddingPlatform.Data;

namespace PuddingPlatform.Services.Pipelines;

/// <summary>ADR-100 任务流水线与统一工作流编排 SQLite 幂等建表引导器。</summary>
public static class TaskPipelineSchemaBootstrapper
{
    private static readonly string[] Ddl =
    [
        TaskWorkflowSchema.Tables,
        """
        CREATE TABLE IF NOT EXISTS pipeline_node_attempts (
            run_id TEXT NOT NULL, node_id TEXT NOT NULL, attempt INTEGER NOT NULL,
            fired_port TEXT, output_json TEXT, sub_agent_run_id TEXT, actual_sub_session_id TEXT,
            started_at INTEGER, finished_at INTEGER, counter_value INTEGER, handoff_json TEXT,
            PRIMARY KEY(run_id, node_id, attempt)
        );
        """,
        """
        CREATE TABLE IF NOT EXISTS pipeline_edge_decisions (
            run_id TEXT NOT NULL, edge_id TEXT NOT NULL, from_node_id TEXT NOT NULL,
            attempt INTEGER NOT NULL, decision INTEGER NOT NULL,
            PRIMARY KEY(run_id, edge_id, attempt)
        );
        """,
        """
        CREATE TABLE IF NOT EXISTS pipeline_definitions (
            graph_id             TEXT    NOT NULL,
            workspace_id         TEXT    NOT NULL,
            title                TEXT    NOT NULL,
            objective            TEXT    NOT NULL,
            current_revision     INTEGER NOT NULL,
            revision_id          TEXT    NOT NULL,
            definition_json      TEXT    NOT NULL,
            created_by           TEXT    NOT NULL,
            created_at           INTEGER NOT NULL,
            updated_at           INTEGER NOT NULL,
            PRIMARY KEY(workspace_id, graph_id)
        );
        """,
        "CREATE INDEX IF NOT EXISTS IX_pipeline_definitions_ws_updated ON pipeline_definitions(workspace_id, updated_at DESC);",

        """
        CREATE TABLE IF NOT EXISTS pipeline_definition_revisions (
            revision_id          TEXT    PRIMARY KEY,
            workspace_id         TEXT    NOT NULL,
            graph_id             TEXT    NOT NULL,
            revision             INTEGER NOT NULL,
            definition_json      TEXT    NOT NULL,
            created_by           TEXT    NOT NULL,
            created_at           INTEGER NOT NULL
        );
        """,
        "CREATE UNIQUE INDEX IF NOT EXISTS IX_pipeline_def_rev_unique ON pipeline_definition_revisions(workspace_id, graph_id, revision);",

        """
        CREATE TABLE IF NOT EXISTS pipeline_runs (
            run_id               TEXT    PRIMARY KEY,
            graph_id             TEXT    NOT NULL,
            revision_id          TEXT    NOT NULL,
            workspace_id         TEXT    NOT NULL,
            task_id              TEXT,
            root_session_id      TEXT    NOT NULL,
            title                TEXT    NOT NULL,
            status               INTEGER NOT NULL,
            definition_json          TEXT    NOT NULL,
            input_payload_json       TEXT,
            trigger_event_id         TEXT,
            default_node_route_key   TEXT,
            default_checker_route_key TEXT,
            created_by               TEXT    NOT NULL,
            created_at           INTEGER NOT NULL,
            updated_at           INTEGER NOT NULL,
            completed_at         INTEGER
        );
        """,
        "CREATE INDEX IF NOT EXISTS IX_pipeline_runs_ws_updated ON pipeline_runs(workspace_id, updated_at DESC);",
        "CREATE INDEX IF NOT EXISTS IX_pipeline_runs_task ON pipeline_runs(workspace_id, task_id);",
        "CREATE INDEX IF NOT EXISTS IX_pipeline_runs_dispatch ON pipeline_runs(status, run_id);",
        """
        CREATE TABLE IF NOT EXISTS pipeline_child_runs (
            parent_run_id TEXT NOT NULL, parent_node_id TEXT NOT NULL, parent_attempt INTEGER NOT NULL,
            ordinal INTEGER NOT NULL, child_run_id TEXT NOT NULL UNIQUE, root_run_id TEXT NOT NULL,
            PRIMARY KEY(parent_run_id, parent_node_id, parent_attempt, ordinal)
        );
        """,
        "CREATE INDEX IF NOT EXISTS IX_pipeline_child_root ON pipeline_child_runs(root_run_id);",

        """
        CREATE TABLE IF NOT EXISTS pipeline_node_runs (
            run_id                         TEXT    NOT NULL,
            node_id                        TEXT    NOT NULL,
            title                          TEXT    NOT NULL,
            kind                           TEXT    NOT NULL,
            status                         INTEGER NOT NULL,
            approval_gate_mode             INTEGER NOT NULL,
            attempt                        INTEGER NOT NULL DEFAULT 1,
            verification_loop_count        INTEGER NOT NULL DEFAULT 0,
            consecutive_no_progress_count  INTEGER NOT NULL DEFAULT 0,
            last_evidence_fingerprint      TEXT,
            sub_session_id                 TEXT,
            lease_id                       TEXT,
            effective_isolation_mode       INTEGER,
            working_directory_path         TEXT,
            git_repository_root            TEXT,
            git_branch_name                TEXT,
            base_commit_sha                TEXT,
            head_commit_sha                TEXT,
            shared_from_lease_id           TEXT,
            last_reply                     TEXT,
            last_question_for_human        TEXT,
            last_verification_decision     INTEGER,
            last_verification_reason       TEXT,
            last_verification_summary      TEXT,
            next_eligible_at               INTEGER,
            updated_at                     INTEGER NOT NULL,
            PRIMARY KEY(run_id, node_id)
        );
        """,
        "CREATE INDEX IF NOT EXISTS IX_pipeline_nodes_dispatch ON pipeline_node_runs(status, run_id, next_eligible_at);",

        """
        CREATE TABLE IF NOT EXISTS pipeline_node_messages (
            message_id           TEXT    PRIMARY KEY,
            run_id               TEXT    NOT NULL,
            node_id              TEXT    NOT NULL,
            role                 TEXT    NOT NULL,
            author_id            TEXT    NOT NULL,
            content              TEXT    NOT NULL,
            reasoning            TEXT,
            tool_calls_json      TEXT,
            created_at           INTEGER NOT NULL
        );
        """,
        "CREATE INDEX IF NOT EXISTS IX_pipeline_node_messages_lookup ON pipeline_node_messages(run_id, node_id, created_at ASC);",

        """
        CREATE TABLE IF NOT EXISTS pipeline_node_verifications (
            verification_id      TEXT    PRIMARY KEY,
            run_id               TEXT    NOT NULL,
            node_id              TEXT    NOT NULL,
            loop_index           INTEGER NOT NULL,
            l1_results_json      TEXT    NOT NULL,
            final_decision       INTEGER NOT NULL,
            next_node_status     INTEGER NOT NULL,
            reason_code          TEXT    NOT NULL,
            summary              TEXT    NOT NULL,
            feedback_to_subagent TEXT,
            question_for_human   TEXT,
            was_downgraded       INTEGER NOT NULL DEFAULT 0,
            created_at           INTEGER NOT NULL
        );
        """,
        "CREATE INDEX IF NOT EXISTS IX_pipeline_verifications_lookup ON pipeline_node_verifications(run_id, node_id, loop_index ASC);",

        """
        CREATE TABLE IF NOT EXISTS pipeline_handoff_envelopes (
            handoff_id                 TEXT    PRIMARY KEY,
            run_id                     TEXT    NOT NULL,
            from_node_id               TEXT    NOT NULL,
            to_node_ids_json           TEXT    NOT NULL,
            version                    INTEGER NOT NULL DEFAULT 1,
            status                     TEXT    NOT NULL,
            summary_markdown           TEXT    NOT NULL,
            git_branch_name            TEXT,
            base_commit_sha            TEXT,
            head_commit_sha            TEXT,
            changed_files_json         TEXT    NOT NULL,
            diff_summary               TEXT    NOT NULL,
            l1_passed                  INTEGER NOT NULL DEFAULT 0,
            l2_decision                INTEGER NOT NULL DEFAULT 0,
            loop_count                 INTEGER NOT NULL DEFAULT 1,
            downstream_context_mode    TEXT    NOT NULL DEFAULT 'append',
            downstream_message_md      TEXT    NOT NULL DEFAULT '',
            edited_by                  TEXT,
            updated_at                 INTEGER NOT NULL
        );
        """,
        "CREATE UNIQUE INDEX IF NOT EXISTS IX_pipeline_handoffs_run_from ON pipeline_handoff_envelopes(run_id, from_node_id);",

        """
        CREATE TABLE IF NOT EXISTS pipeline_handoff_revisions (
            handoff_id                 TEXT    NOT NULL,
            version                    INTEGER NOT NULL,
            edited_by                  TEXT    NOT NULL,
            downstream_context_mode    TEXT    NOT NULL,
            message_markdown           TEXT    NOT NULL,
            comment                    TEXT,
            created_at                 INTEGER NOT NULL,
            PRIMARY KEY(handoff_id, version)
        );
        """,

        """
        CREATE TABLE IF NOT EXISTS pipeline_events (
            event_id             TEXT    PRIMARY KEY,
            run_id               TEXT    NOT NULL,
            sequence             INTEGER NOT NULL,
            event_type           TEXT    NOT NULL,
            node_id              TEXT,
            actor                TEXT    NOT NULL,
            summary              TEXT    NOT NULL,
            occurred_at          INTEGER NOT NULL
        );
        """,
        "CREATE UNIQUE INDEX IF NOT EXISTS IX_pipeline_events_run_seq ON pipeline_events(run_id, sequence);",
        "CREATE INDEX IF NOT EXISTS IX_pipeline_events_run_node_seq ON pipeline_events(run_id, node_id, sequence);",

        """
        CREATE TABLE IF NOT EXISTS pipeline_triggers (
            workspace_id         TEXT    NOT NULL,
            trigger_id           TEXT    NOT NULL,
            graph_id             TEXT    NOT NULL,
            source_kind          INTEGER NOT NULL,
            source_adapter       TEXT    NOT NULL,
            event_type           TEXT    NOT NULL,
            filter_json          TEXT    NOT NULL,
            enabled              INTEGER NOT NULL DEFAULT 1,
            updated_at           INTEGER NOT NULL,
            PRIMARY KEY(workspace_id, trigger_id)
        );
        """,

        """
        CREATE TABLE IF NOT EXISTS pipeline_trigger_deliveries (
            workspace_id         TEXT    NOT NULL,
            idempotency_key      TEXT    NOT NULL,
            event_id             TEXT    NOT NULL,
            triggered_runs_json  TEXT    NOT NULL,
            occurred_at          INTEGER NOT NULL,
            event_type           TEXT    NOT NULL DEFAULT '',
            source_kind          INTEGER NOT NULL DEFAULT 0,
            source_adapter       TEXT    NOT NULL DEFAULT '',
            payload_json         TEXT,
            PRIMARY KEY(workspace_id, idempotency_key)
        );
        """,

        """
        CREATE TABLE IF NOT EXISTS pipeline_custom_events (
            workspace_id         TEXT    NOT NULL,
            event_type           TEXT    NOT NULL,
            display_name         TEXT    NOT NULL,
            description          TEXT    NOT NULL DEFAULT '',
            sample_payload_json  TEXT    NOT NULL DEFAULT '{}',
            updated_at           INTEGER NOT NULL,
            PRIMARY KEY(workspace_id, event_type)
        );
        """,

        """
        CREATE TABLE IF NOT EXISTS pipeline_custom_hooks (
            workspace_id         TEXT    NOT NULL,
            hook_id              TEXT    NOT NULL,
            name                 TEXT    NOT NULL,
            lifecycle_event      TEXT    NOT NULL DEFAULT 'onCompleted',
            action               TEXT    NOT NULL DEFAULT 'emitEvent',
            target_event_type    TEXT,
            payload_template     TEXT,
            description          TEXT    NOT NULL DEFAULT '',
            enabled              INTEGER NOT NULL DEFAULT 1,
            updated_at           INTEGER NOT NULL,
            PRIMARY KEY(workspace_id, hook_id)
        );
        """,

        """
        CREATE TABLE IF NOT EXISTS pipeline_run_counters (
            run_id               TEXT    NOT NULL,
            counter_key          TEXT    NOT NULL,
            current_value        INTEGER NOT NULL DEFAULT 0,
            updated_at           INTEGER NOT NULL,
            PRIMARY KEY(run_id, counter_key)
        );
        """,
        """
        CREATE TRIGGER IF NOT EXISTS pipeline_handoff_snapshot_insert AFTER INSERT ON pipeline_handoff_envelopes
        BEGIN
            UPDATE pipeline_node_attempts SET handoff_json=json_object('version',NEW.version,'status',NEW.status,
                'toNodeIds',json(NEW.to_node_ids_json),'summary',NEW.summary_markdown,'message',NEW.downstream_message_md)
            WHERE run_id=NEW.run_id AND node_id=NEW.from_node_id AND attempt=(
                SELECT attempt FROM pipeline_node_runs WHERE run_id=NEW.run_id AND node_id=NEW.from_node_id);
        END;
        """,
        """
        CREATE TRIGGER IF NOT EXISTS pipeline_handoff_snapshot_update AFTER UPDATE ON pipeline_handoff_envelopes
        WHEN NEW.status <> 'superseded'
        BEGIN
            UPDATE pipeline_node_attempts SET handoff_json=json_object('version',NEW.version,'status',NEW.status,
                'toNodeIds',json(NEW.to_node_ids_json),'summary',NEW.summary_markdown,'message',NEW.downstream_message_md)
            WHERE run_id=NEW.run_id AND node_id=NEW.from_node_id AND attempt=(
                SELECT attempt FROM pipeline_node_runs WHERE run_id=NEW.run_id AND node_id=NEW.from_node_id);
        END;
        """
    ];

    public static async Task EnsureCreatedAsync(
        PlatformDbContext db,
        ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        var conn = db.Database.GetDbConnection();
        var shouldClose = conn.State != ConnectionState.Open;
        if (shouldClose)
            await conn.OpenAsync(cancellationToken);

        try
        {
            foreach (var sql in Ddl)
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = sql;
                await cmd.ExecuteNonQueryAsync(cancellationToken);
            }

            // 存量库幂等补列（pipeline_trigger_deliveries）
            var existingCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await using (var pragma = conn.CreateCommand())
            {
                pragma.CommandText = "PRAGMA table_info(pipeline_trigger_deliveries);";
                await using var reader = await pragma.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                    existingCols.Add(reader.GetString(1));
            }
            var extraCols = new (string Name, string AlterSql)[]
            {
                ("event_type", "ALTER TABLE pipeline_trigger_deliveries ADD COLUMN event_type TEXT NOT NULL DEFAULT '';"),
                ("source_kind", "ALTER TABLE pipeline_trigger_deliveries ADD COLUMN source_kind INTEGER NOT NULL DEFAULT 0;"),
                ("source_adapter", "ALTER TABLE pipeline_trigger_deliveries ADD COLUMN source_adapter TEXT NOT NULL DEFAULT '';"),
                ("payload_json", "ALTER TABLE pipeline_trigger_deliveries ADD COLUMN payload_json TEXT;")
            };
            foreach (var (colName, alterSql) in extraCols)
            {
                if (existingCols.Contains(colName)) continue;
                await using var alter = conn.CreateCommand();
                alter.CommandText = alterSql;
                await alter.ExecuteNonQueryAsync(cancellationToken);
            }

            // 存量库幂等补列（pipeline_runs 模型路由字段）
            var existingRunCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await using (var pragmaRuns = conn.CreateCommand())
            {
                pragmaRuns.CommandText = "PRAGMA table_info(pipeline_runs);";
                await using var reader = await pragmaRuns.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                    existingRunCols.Add(reader.GetString(1));
            }
            var extraRunCols = new (string Name, string AlterSql)[]
            {
                ("trigger_depth", "ALTER TABLE pipeline_runs ADD COLUMN trigger_depth INTEGER NOT NULL DEFAULT 0;"),
                ("correlation_id", "ALTER TABLE pipeline_runs ADD COLUMN correlation_id TEXT;"),
                ("default_node_route_key", "ALTER TABLE pipeline_runs ADD COLUMN default_node_route_key TEXT;"),
                ("default_checker_route_key", "ALTER TABLE pipeline_runs ADD COLUMN default_checker_route_key TEXT;")
            };
            foreach (var (colName, alterSql) in extraRunCols)
            {
                if (existingRunCols.Contains(colName)) continue;
                await using var alter = conn.CreateCommand();
                alter.CommandText = alterSql;
                await alter.ExecuteNonQueryAsync(cancellationToken);
            }

            if (await db.Database.SqlQueryRaw<int>(
                "SELECT 1 AS Value FROM pragma_table_info('workspace_tasks') WHERE name='delivery_revision'").AnyAsync(cancellationToken))
                await Tasks.TaskGateSchema.InstallWorkflowsAsync(db, cancellationToken);

            await db.Database.ExecuteSqlRawAsync(
                "CREATE INDEX IF NOT EXISTS ix_pipeline_runs_chain ON pipeline_runs(workspace_id,correlation_id,graph_id) WHERE correlation_id IS NOT NULL",
                cancellationToken);
            logger?.LogDebug("[TaskPipelineSchemaBootstrapper] Ensured pipeline tables.");
        }
        finally
        {
            if (shouldClose)
                await conn.CloseAsync();
        }
    }
}
