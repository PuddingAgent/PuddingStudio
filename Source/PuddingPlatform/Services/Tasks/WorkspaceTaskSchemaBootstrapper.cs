using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PuddingPlatform.Data;

namespace PuddingPlatform.Services.Tasks;

/// <summary>
/// TB-02/TB-03: workspace_tasks + task_events + task_assignment_attempts 的幂等 SQLite schema bootstrap。
/// <para>
/// 与 <see cref="TaskDispatchSchemaBootstrapper"/> 同风格：EF EnsureCreated 覆盖全新库，
/// 本 bootstrap 覆盖已有库（CREATE TABLE IF NOT EXISTS + 幂等索引）。列名与
/// <see cref="Data.Entities.WorkspaceTaskEntity"/> / <see cref="Data.Entities.TaskEventEntity"/> /
/// <see cref="Data.Entities.TaskAssignmentAttemptEntity"/> 的 [Column] 严格一致。
/// 枚举存 int、时间存 DateTimeOffset（TEXT）、列名 snake_case，与 TB-02 契约一致。
/// </para>
/// </summary>
public static class WorkspaceTaskSchemaBootstrapper
{
    private static readonly string[] DependencyDdl =
    [
        """
        CREATE TABLE IF NOT EXISTS task_dependencies (
            dependency_id       TEXT NOT NULL PRIMARY KEY,
            workspace_id        TEXT NOT NULL,
            predecessor_task_id TEXT NOT NULL,
            successor_task_id   TEXT NOT NULL,
            kind                TEXT NOT NULL DEFAULT 'finish_to_start',
            condition_expr      TEXT NOT NULL DEFAULT 'on_completed',
            allow_early_research INTEGER NOT NULL DEFAULT 0,
            created_at_utc      TEXT NOT NULL,
            CHECK (predecessor_task_id <> successor_task_id)
        );
        """,
        "CREATE UNIQUE INDEX IF NOT EXISTS UX_task_dependencies_edge ON task_dependencies(workspace_id, predecessor_task_id, successor_task_id);",
        "CREATE INDEX IF NOT EXISTS IX_task_dependencies_successor ON task_dependencies(workspace_id, successor_task_id);",
        "CREATE INDEX IF NOT EXISTS IX_task_dependencies_predecessor ON task_dependencies(workspace_id, predecessor_task_id);",
    ];

    internal static async Task EnsureDependenciesAsync(PlatformDbContext db, CancellationToken ct)
    {
        foreach (var sql in DependencyDdl)
            await db.Database.ExecuteSqlRawAsync(sql, ct);
        await EnsureColumnAsync(db, "condition_expr", "TEXT NOT NULL DEFAULT 'on_completed'", ct, "task_dependencies");
        await EnsureColumnAsync(db, "allow_early_research", "INTEGER NOT NULL DEFAULT 0", ct, "task_dependencies");
    }

    private static readonly string[] Ddl =
    [
        // ── workspace_tasks（TB-02 + structured routing）─────────────
        """
        CREATE TABLE IF NOT EXISTS workspace_tasks (
            task_id              TEXT    NOT NULL,
            workspace_id         TEXT    NOT NULL,
            title                TEXT    NOT NULL,
            description          TEXT,
            acceptance_criteria  TEXT,
            status               INTEGER NOT NULL,
            priority             INTEGER NOT NULL,
            execution_window     INTEGER NOT NULL,
            preferred_agent_id   TEXT,
            task_type            TEXT    NOT NULL DEFAULT 'general',
            work_item_kind       TEXT    NOT NULL DEFAULT 'task',
            required_capabilities_json TEXT NOT NULL DEFAULT '[]',
            required_provider_id TEXT,
            required_model_id    TEXT,
            allow_agent_fallback INTEGER NOT NULL DEFAULT 0,
            auto_dispatch_enabled INTEGER NOT NULL DEFAULT 0,
            active_assignment_id TEXT,
            not_before_utc       TEXT,
            due_at_utc           TEXT,
            next_eligible_at_utc TEXT,
            sort_order           INTEGER NOT NULL,
            progress_percent     INTEGER,
            progress_summary     TEXT,
            blocker_kind         TEXT,
            blocker_reason       TEXT,
            failure_code         TEXT,
            failure_reason       TEXT,
            origin               INTEGER,
            version              INTEGER NOT NULL DEFAULT 1,
            created_by           TEXT,
            updated_by           TEXT,
            created_at_utc       TEXT    NOT NULL,
            updated_at_utc       TEXT    NOT NULL,
            completed_at_utc     TEXT,
            failed_at_utc        TEXT,
            archived_at_utc      TEXT,
            parent_task_id       TEXT,
            PRIMARY KEY (task_id)
        );
        """,
        "CREATE UNIQUE INDEX IF NOT EXISTS UX_workspace_tasks_workspace_task ON workspace_tasks(workspace_id, task_id);",
        "CREATE INDEX IF NOT EXISTS IX_workspace_tasks_workspace_status ON workspace_tasks(workspace_id, status);",

        // 保留硬删任务的提交标识，避免迟到的重试重新建卡。
        """
        CREATE TABLE IF NOT EXISTS task_create_requests (
            workspace_id TEXT NOT NULL,
            actor_id     TEXT NOT NULL,
            request_id   TEXT NOT NULL,
            task_id      TEXT NOT NULL,
            PRIMARY KEY (workspace_id, actor_id, request_id)
        ) WITHOUT ROWID;
        """,

        // ── workspace_task_modules（模块目录，单归属多级树，限深 5 层）────
        """
        CREATE TABLE IF NOT EXISTS workspace_task_modules (
            module_id                 TEXT    NOT NULL,
            workspace_id              TEXT    NOT NULL,
            parent_module_id          TEXT,
            name                      TEXT    NOT NULL,
            icon                      TEXT,
            sort_order                INTEGER NOT NULL DEFAULT 0,
            default_write_scopes_json TEXT    NOT NULL DEFAULT '[]',
            created_at_utc            TEXT    NOT NULL,
            updated_at_utc            TEXT    NOT NULL,
            PRIMARY KEY (module_id)
        );
        """,
        "CREATE INDEX IF NOT EXISTS IX_workspace_task_modules_workspace_parent ON workspace_task_modules(workspace_id, parent_module_id);",

        // ── workspace_task_labels（彩色标签，同工作区名称不区分大小写唯一）────
        """
        CREATE TABLE IF NOT EXISTS workspace_task_labels (
            label_id        TEXT    NOT NULL,
            workspace_id    TEXT    NOT NULL,
            name            TEXT    NOT NULL,
            color_token     TEXT    NOT NULL DEFAULT 'gray',
            sort_order      INTEGER NOT NULL DEFAULT 0,
            created_at_utc  TEXT    NOT NULL,
            updated_at_utc  TEXT    NOT NULL,
            PRIMARY KEY (label_id)
        );
        """,
        "CREATE UNIQUE INDEX IF NOT EXISTS UX_workspace_task_labels_workspace_name ON workspace_task_labels(workspace_id, name COLLATE NOCASE);",

        // ── workspace_task_label_links（任务 ↔ 标签 多选关联）────
        """
        CREATE TABLE IF NOT EXISTS workspace_task_label_links (
            workspace_id    TEXT NOT NULL,
            task_id         TEXT NOT NULL,
            label_id        TEXT NOT NULL,
            created_at_utc  TEXT NOT NULL,
            PRIMARY KEY (workspace_id, task_id, label_id)
        );
        """,
        "CREATE INDEX IF NOT EXISTS IX_workspace_task_label_links_workspace_label ON workspace_task_label_links(workspace_id, label_id);",
        "CREATE INDEX IF NOT EXISTS IX_workspace_task_label_links_workspace_task ON workspace_task_label_links(workspace_id, task_id);",

        // ── workspace_task_checklist_items（结构化逐条验收清单）────
        """
        CREATE TABLE IF NOT EXISTS workspace_task_checklist_items (
            item_id         TEXT    NOT NULL,
            workspace_id    TEXT    NOT NULL,
            task_id         TEXT    NOT NULL,
            sort_order      INTEGER NOT NULL DEFAULT 0,
            title           TEXT    NOT NULL,
            check_kind      TEXT    NOT NULL DEFAULT 'manual',
            status          TEXT    NOT NULL DEFAULT 'pending',
            evidence_ref    TEXT    NULL,
            verified_by     TEXT    NULL,
            verified_at_utc TEXT    NULL,
            created_at_utc  TEXT    NOT NULL,
            updated_at_utc  TEXT    NOT NULL,
            PRIMARY KEY (item_id)
        );
        """,
        "CREATE INDEX IF NOT EXISTS IX_workspace_task_checklist_items_workspace_task ON workspace_task_checklist_items(workspace_id, task_id);",

        // ── workspace_task_milestones（排期 / 里程碑容器）────
        """
        CREATE TABLE IF NOT EXISTS workspace_task_milestones (
            milestone_id    TEXT    NOT NULL,
            workspace_id    TEXT    NOT NULL,
            title           TEXT    NOT NULL,
            description     TEXT    NULL,
            target_date_utc TEXT    NULL,
            status          TEXT    NOT NULL DEFAULT 'active',
            sort_order      INTEGER NOT NULL DEFAULT 0,
            created_at_utc  TEXT    NOT NULL,
            updated_at_utc  TEXT    NOT NULL,
            PRIMARY KEY (milestone_id)
        );
        """,
        "CREATE INDEX IF NOT EXISTS IX_workspace_task_milestones_workspace_status ON workspace_task_milestones(workspace_id, status);",

        // ── workspace_saved_task_views（用户收藏的自定义任务筛选视图）────
        """
        CREATE TABLE IF NOT EXISTS workspace_saved_task_views (
            view_id         TEXT    NOT NULL,
            workspace_id    TEXT    NOT NULL,
            owner_id        TEXT    NOT NULL,
            name            TEXT    NOT NULL,
            filter_json     TEXT    NOT NULL,
            sort_order      INTEGER NOT NULL DEFAULT 0,
            created_at_utc  TEXT    NOT NULL,
            updated_at_utc  TEXT    NOT NULL,
            PRIMARY KEY (view_id)
        );
        """,
        "CREATE INDEX IF NOT EXISTS IX_workspace_saved_task_views_workspace_owner ON workspace_saved_task_views(workspace_id, owner_id);",
        "CREATE UNIQUE INDEX IF NOT EXISTS UX_workspace_saved_task_views_workspace_owner_name ON workspace_saved_task_views(workspace_id, owner_id, name COLLATE NOCASE);",

        // Written only by controlled verifiers. Never accept reports from task PATCH, comments or evaluations.
        """
        CREATE TABLE IF NOT EXISTS task_acceptance_evidence (
            workspace_id TEXT NOT NULL, task_id TEXT NOT NULL, task_version INTEGER NOT NULL,
            verification_id TEXT NOT NULL UNIQUE, criteria_json TEXT NOT NULL, checks_json TEXT NOT NULL,
            reports_json TEXT NOT NULL, revoked INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY(workspace_id, task_id, task_version)
        );
        """,
        // ── task_events（每任务独立序号）─────────
        """
        CREATE TABLE IF NOT EXISTS task_events (
            id                   INTEGER PRIMARY KEY AUTOINCREMENT,
            event_id             TEXT    NOT NULL,
            task_id              TEXT    NOT NULL,
            workspace_id         TEXT    NOT NULL,
            sequence             INTEGER NOT NULL,
            event_type           INTEGER NOT NULL,
            actor_id             TEXT,
            detail_json          TEXT,
            assignment_id        TEXT,
            agent_id             TEXT,
            delivery_id          TEXT,
            execution_id         TEXT,
            session_id           TEXT,
            origin               INTEGER,
            priority             INTEGER,
            decision_code        TEXT,
            next_eligible_at_utc TEXT,
            trace_id             TEXT,
            correlation_id       TEXT,
            causation_id         TEXT,
            created_at_utc       TEXT    NOT NULL
        );
        """,
        "CREATE UNIQUE INDEX IF NOT EXISTS UX_task_events_task_sequence ON task_events(task_id, sequence);",
        "CREATE UNIQUE INDEX IF NOT EXISTS UX_task_events_event_id ON task_events(event_id);",
        "CREATE INDEX IF NOT EXISTS IX_task_events_workspace_task ON task_events(workspace_id, task_id);",
        "CREATE INDEX IF NOT EXISTS IX_task_events_workspace_cursor ON task_events(workspace_id, id);",

        // ── task_assignment_attempts（TB-03，11 列）───────────────────
        """
        CREATE TABLE IF NOT EXISTS task_assignment_attempts (
            attempt_id      TEXT    NOT NULL,
            task_id         TEXT    NOT NULL,
            workspace_id    TEXT    NOT NULL,
            agent_id        TEXT    NOT NULL,
            attempt_number  INTEGER NOT NULL DEFAULT 1,
            status          INTEGER NOT NULL,
            window_decision TEXT,
            created_at_utc  TEXT    NOT NULL,
            updated_at_utc  TEXT    NOT NULL,
            active_at_utc   TEXT,
            released_at_utc TEXT,
            PRIMARY KEY (attempt_id)
        );
        """,
        "CREATE INDEX IF NOT EXISTS IX_task_assignment_attempts_task ON task_assignment_attempts(task_id);",
        "CREATE INDEX IF NOT EXISTS IX_task_assignment_attempts_workspace ON task_assignment_attempts(workspace_id);",
        "CREATE UNIQUE INDEX IF NOT EXISTS UX_task_assignment_attempts_task_active ON task_assignment_attempts(task_id) WHERE released_at_utc IS NULL;",

        """
        CREATE TABLE IF NOT EXISTS task_github_issues (
            workspace_id   TEXT NOT NULL,
            root_id        TEXT NOT NULL,
            repository     TEXT NOT NULL,
            issue_number   INTEGER NOT NULL CHECK(issue_number > 0),
            task_id        TEXT NOT NULL REFERENCES workspace_tasks(task_id) ON DELETE CASCADE,
            created_by     TEXT NOT NULL,
            created_at_utc TEXT NOT NULL,
            PRIMARY KEY(workspace_id,root_id,repository,issue_number,task_id)
        );
        """,
        "CREATE INDEX IF NOT EXISTS IX_task_github_issues_task ON task_github_issues(task_id);",

        """
        CREATE TABLE IF NOT EXISTS task_peer_access_events (
            id             INTEGER PRIMARY KEY AUTOINCREMENT,
            workspace_id   TEXT NOT NULL,
            task_id        TEXT NOT NULL REFERENCES workspace_tasks(task_id) ON DELETE CASCADE,
            agent_id       TEXT NOT NULL,
            manager_id     TEXT NOT NULL,
            granted        INTEGER NOT NULL,
            created_at_utc TEXT NOT NULL
        );
        """,
        "CREATE INDEX IF NOT EXISTS IX_task_peer_access_latest ON task_peer_access_events(task_id, workspace_id, agent_id, id);",

        // ── task_comments（TB-11，8 列 + long Id 自增主键）──────────
        """
        CREATE TABLE IF NOT EXISTS task_comments (
            id             INTEGER PRIMARY KEY AUTOINCREMENT,
            comment_id     TEXT    NOT NULL,
            task_id        TEXT    NOT NULL,
            workspace_id   TEXT    NOT NULL,
            author_kind    INTEGER NOT NULL,
            author_id      TEXT,
            content        TEXT    NOT NULL,
            created_at_utc TEXT    NOT NULL
        );
        """,
        "CREATE UNIQUE INDEX IF NOT EXISTS UX_task_comments_comment_id ON task_comments(comment_id);",
        "CREATE INDEX IF NOT EXISTS IX_task_comments_task ON task_comments(task_id);",
        "CREATE INDEX IF NOT EXISTS IX_task_comments_workspace_task ON task_comments(workspace_id, task_id);",
        """
        CREATE TABLE IF NOT EXISTS task_mcp_authors (
            workspace_id TEXT NOT NULL,
            agent_id TEXT NOT NULL,
            display_name TEXT NOT NULL,
            PRIMARY KEY (workspace_id, agent_id)
        );
        """,
        """
        CREATE TABLE IF NOT EXISTS task_post_details (
            comment_id TEXT NOT NULL PRIMARY KEY,
            reply_to TEXT,
            mention TEXT,
            deliverable INTEGER NOT NULL,
            file_name TEXT,
            file_size INTEGER NOT NULL,
            file_data BLOB
        );
        """,
    ];

    public static async Task EnsureCreatedAsync(
        PlatformDbContext db,
        ILogger? logger = null,
        CancellationToken ct = default)
    {
        if (!db.Database.IsSqlite())
        {
            return;
        }

        foreach (var ddl in Ddl)
        {
            try
            {
                await db.Database.ExecuteSqlRawAsync(ddl, ct);
            }
            catch (Exception ex)
            {
                logger?.LogWarning(
                    ex,
                    "[WorkspaceTaskSchema] SQLite schema bootstrap failed: {Ddl}",
                    ddl[..Math.Min(ddl.Length, 96)]);
                throw;
            }
        }

        // CREATE TABLE IF NOT EXISTS 不会为已存在的旧表补列；下方索引引用 sort_order / parent_task_id，
        // 旧库缺列时建索引会报 "no such column"。升级路径：先探测列，缺则幂等 ALTER 补列
        // （物理追加在表末尾），再建索引（IF NOT EXISTS 保证幂等）。
        // Issues and pulls share GitHub's repository-wide number sequence. Preserve existing issue links.
        await EnsureColumnAsync(db, "item_kind", "TEXT NOT NULL DEFAULT 'issue' CHECK(item_kind IN ('issue','pull'))",
            ct, "task_github_issues");
        await EnsureColumnAsync(db, "sort_order", "INTEGER NOT NULL DEFAULT 0", ct);
        await EnsureColumnAsync(db, "notify_user_id", "TEXT", ct, "task_events");
        await EnsureColumnAsync(db, "actor_id", "TEXT", ct, "task_events");
        await EnsureColumnAsync(db, "detail_json", "TEXT", ct, "task_events");
        await EnsureDependenciesAsync(db, ct);
        await EnsureColumnAsync(db, "parent_task_id", "TEXT", ct);
        await EnsureColumnAsync(db, "delivery_revision", "INTEGER NOT NULL DEFAULT 1", ct);
        await EnsureColumnAsync(db, "current_gate_run_id", "TEXT", ct);
        await EnsureColumnAsync(db, "completion_receipt_id", "TEXT", ct);
        await EnsureColumnAsync(db, "write_plan_json", "TEXT", ct);
        await EnsureColumnAsync(db, "work_item_kind", "TEXT NOT NULL DEFAULT 'task'", ct);
        await EnsureColumnAsync(db, "module_id", "TEXT", ct);
        await EnsureColumnAsync(db, "milestone_id", "TEXT", ct);
        await EnsureColumnAsync(db, "resolution", "TEXT", ct);
        await EnsureColumnAsync(db, "converted_to_task_id", "TEXT", ct);
        await EnsureColumnAsync(db, "defect_severity", "TEXT", ct);
        await EnsureColumnAsync(db, "dispatch_policy_template_id", "TEXT", ct);
        await EnsureColumnAsync(db, "verification_rule_pack_ids", "TEXT", ct);
        await EnsureColumnAsync(db, "parallel_group", "TEXT NULL", ct);
        await EnsureColumnAsync(db, "task_number", "INTEGER NOT NULL DEFAULT 0", ct);
        await EnsureColumnAsync(db, "subtask_number", "INTEGER NULL", ct);
        await EnsureColumnAsync(db, "display_key", "TEXT NOT NULL DEFAULT ''", ct);
        await EnsureColumnAsync(db, "triage_state", "TEXT NOT NULL DEFAULT 'accepted'", ct);
        await EnsureColumnAsync(db, "reporter_user_id", "TEXT", ct);
        await EnsureColumnAsync(db, "found_in_release_id", "TEXT", ct);
        await EnsureColumnAsync(db, "found_in_artifact_id", "TEXT", ct);
        await EnsureColumnAsync(db, "fixed_in_release_id", "TEXT", ct);
        await EnsureColumnAsync(db, "acceptance_criteria_markdown", "TEXT", ct);
        await EnsureColumnAsync(db, "test_spec_json", "TEXT", ct);
        await EnsureColumnAsync(db, "test_spec_version", "INTEGER NOT NULL DEFAULT 0", ct);
        await EnsureColumnAsync(db, "implementer_actor_id", "TEXT", ct);
        await EnsureColumnAsync(db, "reviewer_actor_id", "TEXT", ct);
        await db.Database.ExecuteSqlRawAsync(TaskEvidence.Schema, ct);
        await EnsureNumbersAsync(db, ct);
        await db.Database.ExecuteSqlRawAsync(StageStorage.Schema, ct);
        await StageStorage.UpgradePoolsAsync(db, ct);
        await TaskGateSchema.InstallAsync(db, ct);
        await db.Database.ExecuteSqlRawAsync(
            "CREATE INDEX IF NOT EXISTS IX_workspace_tasks_workspace_sort ON workspace_tasks(workspace_id, sort_order);",
            ct);
        await db.Database.ExecuteSqlRawAsync(
            "CREATE INDEX IF NOT EXISTS IX_workspace_tasks_workspace_parent ON workspace_tasks(workspace_id, parent_task_id);",
            ct);
    }

    private static async Task EnsureNumbersAsync(PlatformDbContext db, CancellationToken ct)
    {
        // Seed even fully numbered databases. Neither a missing row nor a lower live maximum
        // can erase a number that was issued before a move or hard delete.
        const string syncCounters = """
            INSERT INTO workspace_task_number_counters (workspace_id, parent_task_id, last_number)
            SELECT workspace_id, '', MAX(task_number) FROM workspace_tasks
            WHERE task_number > 0 GROUP BY workspace_id
            UNION ALL
            SELECT workspace_id, parent_task_id, MAX(subtask_number) FROM workspace_tasks
            WHERE parent_task_id IS NOT NULL AND subtask_number > 0 GROUP BY workspace_id, parent_task_id
            ON CONFLICT (workspace_id, parent_task_id) DO UPDATE
                SET last_number = excluded.last_number WHERE last_number < excluded.last_number;
            """;

        await using var tx = db.Database.CurrentTransaction == null ? await db.Database.BeginTransactionAsync(ct) : null;
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS workspace_task_number_counters (
                workspace_id TEXT NOT NULL,
                parent_task_id TEXT NOT NULL,
                last_number INTEGER NOT NULL,
                PRIMARY KEY (workspace_id, parent_task_id)
            );
            CREATE INDEX IF NOT EXISTS IX_workspace_tasks_number
                ON workspace_tasks(workspace_id, task_number DESC, subtask_number, task_id);
            CREATE INDEX IF NOT EXISTS IX_workspace_tasks_parent_number
                ON workspace_tasks(workspace_id, parent_task_id, subtask_number);
            CREATE UNIQUE INDEX IF NOT EXISTS UX_workspace_tasks_display_key
                ON workspace_tasks(workspace_id, display_key) WHERE task_number > 0;
            """, ct);
        await db.Database.ExecuteSqlRawAsync(syncCounters, ct);
        if (await db.WorkspaceTasks.AnyAsync(t => t.TaskNumber == 0, ct))
        {
            await BackfillNumbersAsync(db, ct);
            await db.Database.ExecuteSqlRawAsync(syncCounters, ct);
        }
        if (tx != null) await tx.CommitAsync(ct);
    }

    private static async Task BackfillNumbersAsync(PlatformDbContext db, CancellationToken ct)
    {
        await db.Database.ExecuteSqlRawAsync("""
            WITH roots AS MATERIALIZED (
                SELECT t.task_id, COALESCE(h.last_number, 0)
                    + ROW_NUMBER() OVER (PARTITION BY t.workspace_id ORDER BY t.created_at_utc, t.task_id) AS num
                FROM workspace_tasks t LEFT JOIN workspace_task_number_counters h
                  ON h.workspace_id = t.workspace_id AND h.parent_task_id = ''
                WHERE t.parent_task_id IS NULL AND t.task_number = 0
            )
            UPDATE workspace_tasks SET task_number = roots.num, display_key = '#' || roots.num
            FROM roots WHERE workspace_tasks.task_id = roots.task_id AND workspace_tasks.task_number = 0;

            WITH children AS MATERIALIZED (
                SELECT c.task_id, p.task_number AS num,
                    COALESCE(h.last_number, 0)
                    + ROW_NUMBER() OVER (PARTITION BY p.task_id ORDER BY c.created_at_utc, c.task_id) AS sub
                FROM workspace_tasks c JOIN workspace_tasks p
                  ON p.workspace_id = c.workspace_id AND p.task_id = c.parent_task_id
                LEFT JOIN workspace_task_number_counters h
                  ON h.workspace_id = p.workspace_id AND h.parent_task_id = p.task_id
                WHERE p.parent_task_id IS NULL AND p.task_number > 0 AND c.task_number = 0
            )
            UPDATE workspace_tasks SET task_number = children.num, subtask_number = children.sub,
                display_key = printf('#%d_%02d', children.num, children.sub)
            FROM children WHERE workspace_tasks.task_id = children.task_id AND workspace_tasks.task_number = 0;
            """, ct);
    }

    /// <summary>
    /// 幂等补列：workspace_tasks 缺 <paramref name="column"/> 时按 <paramref name="declaredType"/>
    /// ALTER TABLE ADD COLUMN（物理追加在表末尾）。列名与类型均为编译期常量，无注入面。
    /// </summary>
    private static async Task EnsureColumnAsync(
        PlatformDbContext db,
        string column,
        string declaredType,
        CancellationToken ct, string table = "workspace_tasks")
    {
        var rows = await db.Database.SqlQuery<int>(
            $"SELECT COUNT(*) AS Value FROM pragma_table_info({table}) WHERE name = {column}")
            .ToListAsync(ct);
        if (rows.Single() > 0)
        {
            return;
        }

        await db.Database.ExecuteSqlRawAsync(
            $"ALTER TABLE {table} ADD COLUMN {column} {declaredType};",
            ct);
    }
}
