import hashlib
import io
import json
import runpy
import sqlite3
import sys
import tempfile
import unittest
from contextlib import closing, redirect_stderr, redirect_stdout
from datetime import UTC, date, datetime, timedelta
from pathlib import Path
from unittest.mock import patch


TOOLS_DIR = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(TOOLS_DIR))

import query_metrics


class QueryMetricsTests(unittest.TestCase):
    def test_tool_usage_summarizes_success_failure_and_retry_recovery(self):
        with _sample_db() as db_path:
            rows = query_metrics.query_tool_usage(db_path, days=0)

        self.assertEqual(1, len(rows))
        row = rows[0]
        self.assertEqual("bash", row["toolName"])
        self.assertEqual(3, row["calls"])
        self.assertEqual(2, row["success"])
        self.assertEqual(1, row["failed"])
        self.assertEqual(0.666667, row["successRate"])
        self.assertEqual(0.5, row["avgFailuresBeforeSuccess"])
        self.assertEqual("permission denied", row["lastError"])

    def test_llm_latency_combines_runtime_activity_and_token_usage(self):
        with _sample_db() as db_path:
            rows = query_metrics.query_llm_latency(db_path, days=0)

        self.assertEqual(1, len(rows))
        row = rows[0]
        self.assertEqual("https://llm.example/v1", row["provider"])
        self.assertEqual("m1", row["model"])
        self.assertEqual(1, row["calls"])
        self.assertEqual(1200, row["avgDurationMs"])
        self.assertEqual(30, row["totalTokens"])
        self.assertEqual("0.030000", row["totalCost"])

    def test_cache_hit_rate_groups_by_prefix(self):
        with _sample_db() as db_path:
            rows = query_metrics.query_cache_hit_rate(db_path, days=0)

        self.assertEqual(1, len(rows))
        row = rows[0]
        self.assertEqual("prefix-a", row["prefixHash"])
        self.assertEqual(10, row["cacheHitTokens"])
        self.assertEqual(5, row["cacheMissTokens"])
        self.assertEqual(0.666667, row["hitRate"])

    def test_context_layer_stats_reports_ratio_cache_and_volatility(self):
        with _sample_db() as db_path:
            rows = query_metrics.query_context_layer_stats(db_path, days=0, provider_id="p1")

        self.assertEqual(2, len(rows))
        by_layer = {row["layerName"]: row for row in rows}
        static = by_layer["L0-STATIC"]
        recent = by_layer["L5-RECENT"]
        self.assertEqual(90, static["tokenCount"])
        self.assertEqual(0.45, static["tokenShare"])
        self.assertEqual(45.0, static["medianTokens"])
        self.assertEqual(1.0, static["medianCacheHitRate"])
        self.assertEqual(0.0, static["changeRate"])
        self.assertEqual(110, recent["tokenCount"])
        self.assertEqual(0.55, recent["tokenShare"])
        self.assertEqual(55.0, recent["medianTokens"])
        self.assertEqual(0.25, recent["medianCacheHitRate"])
        self.assertEqual(0.5, recent["changeRate"])
        self.assertEqual({"history_changed": 1}, recent["changeReasons"])

    def test_session_efficiency_counts_events_tools_and_tokens(self):
        with _sample_db() as db_path:
            rows = query_metrics.query_session_efficiency(db_path, session_id="s1", days=0)

        self.assertEqual(1, len(rows))
        row = rows[0]
        self.assertEqual("s1", row["sessionId"])
        self.assertEqual(2, row["events"])
        self.assertEqual(5, row["deltaChars"])
        self.assertEqual(1, row["thinkingChars"])
        self.assertEqual(3, row["toolCalls"])
        self.assertEqual(1, row["toolFailures"])
        self.assertEqual(30, row["tokens"])

    def test_tool_usage_prefers_telemetry_metric_events(self):
        with _sample_db() as db_path:
            _insert_telemetry_rows(db_path)
            rows = query_metrics.query_tool_usage(db_path, days=0)

        self.assertEqual(1, len(rows))
        row = rows[0]
        self.assertEqual("browser", row["toolName"])
        self.assertEqual(2, row["calls"])
        self.assertEqual(1, row["success"])
        self.assertEqual(1, row["failed"])
        self.assertEqual(13, row["estimatedInputTokens"])
        self.assertEqual(21, row["estimatedOutputTokens"])
        self.assertEqual(72, row["totalOutputChars"])
        self.assertEqual(9, row["totalErrorChars"])
        self.assertEqual(81, row["totalTextChars"])
        self.assertEqual(1, row["oversizedResults"])

    def test_tool_output_stats_lists_oversized_metric_rows(self):
        with _sample_db() as db_path:
            _insert_telemetry_rows(db_path)
            rows = query_metrics.query_tool_output_stats(db_path, days=0, min_chars=50)

        self.assertEqual(1, len(rows))
        row = rows[0]
        self.assertEqual("browser", row["toolName"])
        self.assertEqual("metric-2", row["metricId"])
        self.assertEqual(77, row["totalTextChars"])
        self.assertEqual("warning", row["outputSizeLevel"])

    def test_telemetry_summary_groups_by_category_name_status(self):
        with _sample_db() as db_path:
            _insert_telemetry_rows(db_path)
            rows = query_metrics.query_telemetry_summary(db_path, days=0)

        keys = {(row["category"], row["name"], row["status"]): row for row in rows}
        self.assertEqual(1, keys[("tool", "tool.call", "succeeded")]["count"])
        self.assertEqual(40, keys[("tool", "tool.call", "failed")]["maxDurationMs"])

    def test_subconscious_jobs_summarizes_memory_metrics(self):
        with _sample_db() as db_path:
            _insert_subconscious_job_rows(db_path)
            rows = query_metrics.query_subconscious_jobs(db_path, days=0)

        self.assertEqual(1, len(rows))
        row = rows[0]
        self.assertEqual("memory.consolidate_session", row["jobType"])
        self.assertEqual("session.compressed", row["sourceHookName"])
        self.assertEqual(7, row["events"])
        self.assertEqual(2, row["jobs"])
        self.assertEqual(2, row["enqueued"])
        self.assertEqual(1, row["leases"])
        self.assertEqual(1, row["completed"])
        self.assertEqual(1, row["retried"])
        self.assertEqual(1, row["deadLettered"])
        self.assertEqual(1, row["scheduleSkips"])
        self.assertEqual({"skip_cooldown": 1}, row["skipReasons"])
        self.assertEqual(2, row["sessions"])
        self.assertEqual(0.5, row["completionRate"])
        self.assertEqual(0.5, row["retryRate"])
        self.assertEqual(0.5, row["deadLetterRate"])
        self.assertEqual("model unavailable", row["lastError"])


class ReadOnlyMetricsTests(unittest.TestCase):
    def test_uri_escapes_path_and_cannot_create_a_database(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "样本 #1%.db"
            with self.assertRaises(FileNotFoundError):
                query_metrics._connect_readonly(path)
            self.assertFalse(path.exists())
            with closing(sqlite3.connect(path)) as fixture:
                fixture.execute("CREATE TABLE fixture(value)")
            with closing(query_metrics._connect_readonly(path)) as db:
                self.assertIsNotNone(db.execute("SELECT count(*) FROM fixture").fetchone())
                with self.assertRaisesRegex(sqlite3.OperationalError, "readonly"):
                    db.execute("INSERT INTO fixture VALUES (1)")

    def test_all_loaders_use_indexed_bounds_before_limit(self):
        sources = [
            ("runtime_activity", "started_at_utc", query_metrics._load_runtime_activities),
            ("session_event_log", "recorded_at", query_metrics._load_session_events),
            ("TokenUsageEvents", "OccurredAtUtc", query_metrics._load_token_usage_events),
            ("context_layer_metric_events", "occurred_at_utc", query_metrics._load_context_layer_events),
            ("telemetry_metric_events", "occurred_at_utc", query_metrics._load_telemetry_metrics),
        ]
        with _sample_db() as path:
            _insert_telemetry_rows(path)
            with closing(sqlite3.connect(path)) as db:
                for table, col, _ in sources:
                    db.execute(f"CREATE INDEX idx_{table} ON {table}({col})")
                    sep = " " if table in ("TokenUsageEvents", "context_layer_metric_events") else "T"
                    db.execute(f"UPDATE {table} SET {col} = ?", (f"2026-05-31{sep}12:00:00+00:00",))
                    for stamp in ("2026-05-31@11:59:59", "2026-06-01@12:00:00"):
                        db.execute(f"INSERT INTO {table} ({col}) VALUES (?)", (stamp.replace("@", sep) + "+00:00",))
                db.commit()

            with patch.object(query_metrics, "datetime") as clock:
                clock.now.return_value = datetime(2026, 6, 1, 12, tzinfo=UTC)
                for table, col, loader in sources:
                    with self.subTest(table=table):
                        with closing(query_metrics._connect_readonly(path)) as db:
                            statements = []
                            db.set_trace_callback(statements.append)
                            with patch.object(query_metrics, "_connect_readonly", return_value=db):
                                rows = loader(path, days=1, **({"limit": 1} if table == "session_event_log" else {}))
                        self.assertTrue(rows)
                        self.assertTrue(all("05-31" in r["timestamp"] and "12:00" in r["timestamp"] for r in rows))
                        sql = statements[-1]
                        with closing(query_metrics._connect_readonly(path)) as reader:
                            plan = list(reader.execute("EXPLAIN QUERY PLAN " + sql))
                        self.assertIn(f"{col}>? AND {col}<?", plan[0]["detail"])
                        self.assertIn(f"idx_{table}", plan[0]["detail"])
                        self.assertGreater(len(loader(path, days=0)), len(rows))

    def test_negative_days_cannot_trigger_unbounded_scan(self):
        with patch.object(sys, "argv", ["query_metrics.py", "tool-usage", "--days", "-1"]):
            with redirect_stderr(io.StringIO()), self.assertRaises(SystemExit) as error:
                query_metrics.main()
        self.assertEqual(2, error.exception.code)

    def test_importing_dev_up_never_runs_the_launcher(self):
        entry = TOOLS_DIR.parents[1] / "dev-up.py"
        with patch.object(sys, "argv", ["query_metrics.py", "--compare"]):
            module = runpy.run_path(str(entry))
            self.assertEqual(["query_metrics.py", "--compare"], sys.argv)
        self.assertTrue(callable(module["backend_environment"]))


class ComparisonTests(unittest.TestCase):
    def setUp(self):
        self.db = self.enterContext(_sample_db())
        self.directory = self.db.parent
        self.start, self.end = query_metrics._day_window(date(2026, 5, 31), "00:00", "24:00")
        self.base = int(self.start.timestamp() * 1000)
        with closing(sqlite3.connect(self.db)) as db:
            db.executescript("""
                CREATE TABLE chat_execution_commands(
                    workspace_id, agent_instance_id, session_id, trace_id, status, metadata_json,
                    created_at INTEGER, started_at INTEGER, completed_at INTEGER);
                CREATE INDEX idx_commands ON chat_execution_commands(status, created_at);
                CREATE INDEX idx_metrics ON telemetry_metric_events(workspace_id, occurred_at_utc);
                CREATE TABLE workspace_tasks(workspace_id, task_id, status, priority, task_type, created_at_utc);
                CREATE TABLE task_events(workspace_id, task_id, event_type, created_at_utc, decision_code);
                CREATE INDEX idx_cards ON workspace_tasks(workspace_id, task_id);
                CREATE INDEX idx_events ON task_events(workspace_id, task_id);
                INSERT INTO workspace_tasks VALUES
                    ('default','p1',12,1,'bugfix','2026-05-31T03:20:00Z'),
                    ('default','docs',12,1,'docs','2026-05-31T03:20:00Z'),
                    ('default','failed',12,1,'feature','2026-05-31T03:20:00Z'),
                    ('default','next',12,1,'feature','2026-05-31T03:20:00Z');
                INSERT INTO task_events VALUES
                    ('default','p1',18,'2026-05-31 04:00:00+00:00','已合入 master'),
                    ('default','docs',18,'2026-05-31 04:00:00+00:00','合并'),
                    ('default','failed',18,'2026-05-31 04:01:00+00:00','未合入'),
                    ('default','next',18,'2026-05-31 16:00:00+00:00','合并');
            """)
            db.executemany("""
                INSERT INTO chat_execution_commands VALUES ('default', ?, ?, ?, ?, ?, ?, ?, ?)
            """, [
                (agent, session, trace, status, json.dumps(meta), self.base + a, self.base + a, self.base + b)
                for agent, session, trace, status, meta, a, b in [
                    (query_metrics.CONTROLLER, "main", "beat", "succeeded", {"heartbeat_seq": "1"}, 0, 15000),
                    (query_metrics.CONTROLLER, "main", "fail", "failed", {}, 41400000, 41500000),
                    (query_metrics.CONTROLLER, "other", "other", "succeeded", {}, 41501000, 41508000),
                    (query_metrics.CONTROLLER, "main", "merge", "succeeded",
                     {"reply_follow_up": "true"}, 41515000, 43315000),
                    ("agent-b", "b", "b", "succeeded", {}, 41400000, 41500000),
                    ("agent-b", "b", "b2", "succeeded", {}, 41450000, 41500000),
                ]
            ])
            db.executemany("""
                INSERT INTO telemetry_metric_events
                    (workspace_id, occurred_at_utc, category, name, status, trace_id, dimensions_json)
                VALUES ('default', ?, ?, ?, ?, ?, ?)
            """, [
                ("2026-05-31T03:31:00Z", "llm", "llm.chat_stream", "failed", "fail",
                 '{"cause_category":"transport","cause_retryable":"true"}'),
                ("2026-05-30T16:00:00Z", "tool", "tool.call", "succeeded", "beat", '{"tool_name":"bootstrap_reboot"}'),
                ("2026-05-30T16:00:00Z", "tool", "tool.execution", "succeeded", "beat", '{"tool_name":"bootstrap_reboot"}'),
                ("2026-05-31T16:00:00Z", "tool", "tool.call", "succeeded", "next", '{"tool_name":"bootstrap_reboot"}'),
            ])
            db.commit()
        def turn(stamp, ms, sid="main"):
            return json.dumps(dict(
                sessionKey=hashlib.sha256(sid.encode()).hexdigest().upper(),
                completedAt=stamp, contextStagesMs={"memory_recall": ms}, contextAssembleMs=3000,
                llmPrepareMs=200, modelMs=8000, toolMs=20, roundCount=2, tools=[{"tool": "sleep"}], stopReason="Done"))
        (self.directory / "harness-2026-05-30.jsonl").write_text("\n".join([
            turn("2026-05-30T15:59:59Z", 9999), turn("2026-05-30T16:00:12Z", 0)
        ]), encoding="utf-8-sig")
        (self.directory / "harness-2026-05-31.jsonl").write_text("\n".join([
            turn("2026-05-31T04:00:00Z", 3000), turn("2026-05-31T04:00:00Z", 9999, "b"),
            turn("2026-05-31T16:00:00Z", 9999), "{"
        ]), encoding="utf-8")

    def test_bjt_comparison_and_explain(self):
        with redirect_stderr(io.StringIO()) as output:
            result = query_metrics.compare_metrics(self.db, self.directory, self.start, self.end, explain=True)
        self.assertIn("idx_commands (status=? AND created_at>? AND created_at<?)", output.getvalue())
        self.assertIn("idx_metrics (workspace_id=? AND occurred_at_utc>? AND occurred_at_utc<?)", output.getvalue())
        self.assertIn("跳过无效记录", output.getvalue())
        self.assertEqual(2, result["recallSamples"])
        self.assertEqual(1500, result["recallP50Ms"])
        self.assertEqual(3000, result["recallP95Ms"])
        self.assertEqual([11220], result["heartbeatMs"])
        self.assertEqual([1800000], result["mergeMs"])
        self.assertEqual(15000, result["maxGapMs"])
        self.assertEqual(15000, result["maxCardGapMs"])
        self.assertEqual(round(100 * 100 / (297 * 60), 3), result["parallelPct"])
        self.assertEqual([2400000], result["p1CycleMs"])
        self.assertEqual(1, result["reboots"])

    def test_command_line_table_and_empty_window(self):
        argv = ["query_metrics.py", "--compare", "--db", str(self.db), "--day", "2026-05-31",
                "--telemetry-dir", str(self.directory), "--until", "00:01"]
        with patch.object(sys, "argv", argv), redirect_stdout(io.StringIO()) as output:
            self.assertEqual(0, query_metrics.main())
        table = [line for line in output.getvalue().splitlines() if line.startswith("|")]
        self.assertEqual(9, len(table))
        self.assertIn("基线 12-24", table[0])
        self.assertIn("11.2 s", table[3])
        self.assertNotIn("main", output.getvalue())
        with redirect_stderr(io.StringIO()) as errors:
            tomorrow = self.end + timedelta(days=1)
            next_day = query_metrics.compare_metrics(self.db, self.directory, self.end, tomorrow)
            empty = query_metrics.compare_metrics(self.db, self.directory, tomorrow, tomorrow + timedelta(days=1))
        self.assertEqual(1, next_day["reboots"])
        self.assertIsNone(empty["recallP95Ms"])
        self.assertIsNone(empty["reboots"])
        self.assertIsNone(empty["parallelPct"])
        self.assertIn("缺少", errors.getvalue())

    def test_parallel_clipping_and_distinct_agents(self):
        def command(agent, start, end):
            return {"agent_instance_id": agent, "started_at": self.base + start,
                    "completed_at": self.base + end if end else None}
        commands = [command("a", 0, None), command("a", 0, 86400000), command("b", 0, 41460000),
                    command("c", 59160000, 86400000)]
        self.assertEqual(round(200 / 297, 3), query_metrics._parallel_share(commands, self.start, self.end))

    def test_failure_without_retryable_evidence_or_followup(self):
        failure = dict(status="failed", session_id="s", trace_id="a", started_at=0, completed_at=20)
        unknown = query_metrics._controller_metrics([failure], [], set(), [])
        self.assertIsNone(unknown["maxGapMs"])
        self.assertEqual(0, unknown["unresolvedFailures"])
        unresolved = query_metrics._controller_metrics([failure], [], {"a"}, [])
        self.assertIsNone(unresolved["maxGapMs"])
        self.assertEqual(1, unresolved["unresolvedFailures"])

    def test_same_command_resume_subtracts_request_duration(self):
        with closing(sqlite3.connect(self.db)) as db:
            db.execute("UPDATE chat_execution_commands SET status='succeeded' WHERE trace_id='fail'")
            db.execute("UPDATE telemetry_metric_events SET duration_ms=8000 WHERE trace_id='fail'")
            db.execute("""
                INSERT INTO telemetry_metric_events
                    (workspace_id, occurred_at_utc, category, name, status, trace_id)
                VALUES ('default', '2026-05-31T03:31:20Z', 'llm', 'llm.chat_stream', 'started', 'fail')
            """)
            db.commit()
        with redirect_stderr(io.StringIO()):
            data = query_metrics.compare_metrics(self.db, self.directory, self.start, self.end)
        self.assertEqual(12000, data["maxGapMs"])
        self.assertEqual(0, data["unresolvedFailures"])

    def test_invalid_bjt_interval_is_rejected(self):
        for a, b in (("17:30", "17:00"), ("23:59", "24:30"), ("11:30", "11:30")):
            with self.assertRaises(ValueError):
                query_metrics._day_window(self.start.date(), a, b)


class _sample_db:
    def __enter__(self):
        self.temp_dir = tempfile.TemporaryDirectory()
        db_path = Path(self.temp_dir.name) / "pudding_platform.db"
        conn = sqlite3.connect(db_path)
        try:
            conn.executescript(
                """
                create table runtime_activity (
                    activity_id text,
                    trace_id text,
                    correlation_id text,
                    session_id text,
                    workspace_id text,
                    execution_id text,
                    component text,
                    operation text,
                    status text,
                    started_at_utc text,
                    ended_at_utc text,
                    duration_ms integer,
                    severity text,
                    summary text,
                    metadata_json text,
                    error_code text,
                    error_message text
                );

                create table session_event_log (
                    id integer primary key,
                    session_id text,
                    workspace_id text,
                    sequence_num integer,
                    event_type text,
                    data text,
                    recorded_at text,
                    trace_id text,
                    correlation_id text,
                    execution_id text,
                    component text,
                    operation text
                );

                create table TokenUsageEvents (
                    SourceType text,
                    SourceId text,
                    WorkspaceId text,
                    SessionId text,
                    ProviderId text,
                    ModelId text,
                    OccurredAtUtc text,
                    YearMonth text,
                    PromptTokens integer,
                    CompletionTokens integer,
                    TotalTokens integer,
                    CacheHitTokens integer,
                    CacheMissTokens integer,
                    CacheEligibleTokens integer,
                    CacheHitRate real,
                    InputCost text,
                    OutputCost text,
                    CacheHitCost text,
                    TotalCost text,
                    PrefixHash text,
                    SystemPromptHash text,
                    ToolSpecHash text,
                    MemoryHash text,
                    FewShotHash text,
                    PrefixChangeReason text,
                    PrefixMessageCount integer,
                    PrefixToolCount integer
                );

                create table telemetry_metric_events (
                    metric_id text,
                    trace_id text,
                    correlation_id text,
                    session_id text,
                    workspace_id text,
                    execution_id text,
                    category text,
                    name text,
                    status text,
                    occurred_at_utc text,
                    duration_ms integer,
                    count_value integer,
                    numeric_value real,
                    unit text,
                    severity text,
                    summary text,
                    dimensions_json text,
                    debug_json text,
                    error_code text,
                    error_message text
                );

                create table context_layer_metric_events (
                    source_type text,
                    source_id text,
                    workspace_id text,
                    session_id text,
                    provider_id text,
                    model_id text,
                    occurred_at_utc text,
                    assembler_version text,
                    layout_version text,
                    layer_name text,
                    layer_order integer,
                    layer_role text,
                    token_count integer,
                    char_count integer,
                    content_hash text,
                    previous_hash text,
                    is_changed integer,
                    change_reason text,
                    starts_at_token integer,
                    ends_at_token integer,
                    is_cache_eligible integer,
                    estimated_cache_hit_tokens integer,
                    estimated_cache_miss_tokens integer,
                    estimated_cache_hit_rate real,
                    confidence text,
                    truncated_tokens integer,
                    truncated_reason text,
                    created_at_utc text
                );
                """
            )
            conn.executemany(
                """
                insert into runtime_activity values (
                    ?, 'trace1', 'trace1', 's1', 'default', 'exec1',
                    ?, ?, ?, ?, ?, ?, 'info', ?, ?, ?, ?
                )
                """,
                [
                    (
                        "tool-1", "tool_runner", "execute_tool", "failed",
                        "2026-05-31T00:00:01+00:00", "2026-05-31T00:00:01.100+00:00", 100,
                        "Tool failed", '{"tool_name":"bash"}', "tool_failed", "permission denied",
                    ),
                    (
                        "tool-2", "tool_runner", "execute_tool", "succeeded",
                        "2026-05-31T00:00:02+00:00", "2026-05-31T00:00:02.200+00:00", 200,
                        "Tool ok", '{"tool_name":"bash"}', None, None,
                    ),
                    (
                        "tool-3", "tool_runner", "execute_tool", "succeeded",
                        "2026-05-31T00:00:03+00:00", "2026-05-31T00:00:03.300+00:00", 300,
                        "Tool ok", '{"tool_name":"bash"}', None, None,
                    ),
                    (
                        "llm-1", "llm_gateway", "chat_stream", "succeeded",
                        "2026-05-31T00:00:04+00:00", "2026-05-31T00:00:05.200+00:00", 1200,
                        "LLM ok", '{"endpoint":"https://llm.example/v1","model":"m1"}', None, None,
                    ),
                ],
            )
            conn.executemany(
                """
                insert into session_event_log (
                    session_id, workspace_id, sequence_num, event_type, data,
                    recorded_at, trace_id, correlation_id, execution_id, component, operation
                ) values (?, ?, ?, ?, ?, ?, 'trace1', 'trace1', 'exec1', 'session_state', ?)
                """,
                [
                    ("s1", "default", 1, "thinking", '{"delta":"t"}', "2026-05-31T00:00:00+00:00", "append:thinking"),
                    ("s1", "default", 2, "delta", '{"delta":"hello"}', "2026-05-31T00:00:06+00:00", "append:delta"),
                ],
            )
            conn.execute(
                """
                insert into TokenUsageEvents values (
                    'chat_message', 'm1', 'default', 's1', 'https://llm.example/v1', 'm1',
                    '2026-05-31T00:00:05+00:00', '2026-05',
                    20, 10, 30, 10, 5, 15, 0.666667,
                    '0.010000', '0.010000', '0.010000', '0.030000',
                    'prefix-a', 'system-a', 'tool-a', null, null, null, 2, 1
                )
                """
            )
            conn.executemany(
                """
                insert into context_layer_metric_events values (
                    'chat_message', ?, 'default', 's1', 'p1', 'm1', ?,
                    'context-pipeline-v1', 'default-linear-v1',
                    ?, ?, ?, ?, 0, ?, ?, ?, ?, 0, 0, 1, ?, ?, ?, 'estimated', 0, null, ?
                )
                """,
                [
                    (
                        "call-1", "2026-05-31T00:00:05+00:00",
                        "L0-STATIC", 0, "stable_prefix", 40, "static-a", None, 0, None,
                        40, 0, 1.0, "2026-05-31T00:00:05+00:00",
                    ),
                    (
                        "call-1", "2026-05-31T00:00:05+00:00",
                        "L5-RECENT", 5, "dynamic_history", 60, "recent-a", None, 0, None,
                        30, 30, 0.5, "2026-05-31T00:00:05+00:00",
                    ),
                    (
                        "call-2", "2026-05-31T00:00:06+00:00",
                        "L0-STATIC", 0, "stable_prefix", 50, "static-a", "static-a", 0, None,
                        50, 0, 1.0, "2026-05-31T00:00:06+00:00",
                    ),
                    (
                        "call-2", "2026-05-31T00:00:06+00:00",
                        "L5-RECENT", 5, "dynamic_history", 50, "recent-b", "recent-a", 1, "history_changed",
                        0, 50, 0.0, "2026-05-31T00:00:06+00:00",
                    ),
                ],
            )
            conn.commit()
        finally:
            conn.close()
        self.db_path = db_path
        return db_path

    def __exit__(self, exc_type, exc, tb):
        self.temp_dir.cleanup()


def _insert_telemetry_rows(db_path: Path) -> None:
    conn = sqlite3.connect(db_path)
    try:
        conn.executemany(
            """
            insert into telemetry_metric_events values (
                ?, 'trace1', 'trace1', 's1', 'default', 'exec1',
                'tool', 'tool.call', ?, ?, ?, 1, null, 'call', 'info',
                ?, ?, null, ?, ?
            )
            """,
            [
                (
                    "metric-1", "succeeded", "2026-05-31T00:00:01+00:00", 20,
                    "Tool ok",
                    '{"tool_name":"browser","estimated_input_tokens":"5","estimated_output_tokens":"8","output_char_count":"4","output_line_count":"1","error_char_count":"0","error_line_count":"0","total_text_char_count":"4","total_text_line_count":"1","output_size_level":"normal"}',
                    None, None,
                ),
                (
                    "metric-2", "failed", "2026-05-31T00:00:02+00:00", 40,
                    "Tool failed",
                    '{"tool_name":"browser","estimated_input_tokens":"8","estimated_output_tokens":"13","output_char_count":"68","output_line_count":"2","error_char_count":"9","error_line_count":"1","total_text_char_count":"77","total_text_line_count":"3","output_size_level":"warning"}',
                    "tool_failed", "bad input",
                ),
            ],
        )
        conn.commit()
    finally:
        conn.close()


def _insert_subconscious_job_rows(db_path: Path) -> None:
    conn = sqlite3.connect(db_path)
    try:
        conn.executemany(
            """
            insert into telemetry_metric_events values (
                ?, 'trace1', 'trace1', ?, 'default', 'exec1',
                'memory', ?, ?, ?, null, 1, null, 'job', ?,
                ?, ?, null, ?, ?
            )
            """,
            [
                (
                    "memory-1", "s1", "subconscious_job.enqueue", "succeeded",
                    "2026-05-31T00:00:01+00:00", "info", "Subconscious job pending",
                    '{"job_id":"job-1","job_type":"memory.consolidate_session","source_hook_name":"session.compressed","job_status":"pending","retry_count":"0"}',
                    None, None,
                ),
                (
                    "memory-2", "s1", "subconscious_job.lease", "started",
                    "2026-05-31T00:00:02+00:00", "info", "Subconscious job running",
                    '{"job_id":"job-1","job_type":"memory.consolidate_session","source_hook_name":"session.compressed","job_status":"running","retry_count":"0"}',
                    None, None,
                ),
                (
                    "memory-3", "s1", "subconscious_job.complete", "succeeded",
                    "2026-05-31T00:00:03+00:00", "info", "Subconscious job completed",
                    '{"job_id":"job-1","job_type":"memory.consolidate_session","source_hook_name":"session.compressed","job_status":"completed","retry_count":"0"}',
                    None, None,
                ),
                (
                    "memory-4", "s2", "subconscious_job.enqueue", "succeeded",
                    "2026-05-31T00:00:04+00:00", "info", "Subconscious job pending",
                    '{"job_id":"job-2","job_type":"memory.consolidate_session","source_hook_name":"session.compressed","job_status":"pending","retry_count":"0"}',
                    None, None,
                ),
                (
                    "memory-5", "s2", "subconscious_job.retry", "retried",
                    "2026-05-31T00:00:05+00:00", "warning", "Subconscious job retrying",
                    '{"job_id":"job-2","job_type":"memory.consolidate_session","source_hook_name":"session.compressed","job_status":"dead_letter","retry_count":"3"}',
                    None, "model unavailable",
                ),
                (
                    "memory-6", "s2", "subconscious_job.dead_letter", "failed",
                    "2026-05-31T00:00:06+00:00", "warning", "Subconscious job dead letter",
                    '{"job_id":"job-2","job_type":"memory.consolidate_session","source_hook_name":"session.compressed","job_status":"dead_letter","retry_count":"3"}',
                    "subconscious_job_failed", "model unavailable",
                ),
                (
                    "memory-7", "s2", "subconscious_job.schedule_skip", "deferred",
                    "2026-05-31T00:00:07+00:00", "info", "Subconscious scheduling skipped",
                    '{"job_type":"memory.consolidate_session","source_hook_name":"session.compressed","skip_reason":"skip_cooldown"}',
                    None, None,
                ),
            ],
        )
        conn.commit()
    finally:
        conn.close()


if __name__ == "__main__":
    unittest.main()
