"""Regression tests against a disposable, metadata-only platform database."""
import runpy
import sqlite3
import subprocess
import sys
import tempfile
import unittest
from contextlib import closing
from datetime import datetime, timezone
from pathlib import Path

SCRIPT = Path(__file__).resolve().parents[1] / "Tools/Dev/task-card-audit.py"
audit = runpy.run_path(str(SCRIPT))["audit"]
NOW = datetime(2026, 12, 27, 12, tzinfo=timezone.utc)


class AuditTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.db = Path(directory.name) / "task #1.db"
        self.populate("""
            CREATE TABLE workspace_tasks(task_id, workspace_id, display_key, status,
                updated_at_utc, active_assignment_id, current_gate_run_id);
            CREATE TABLE task_events(task_id, workspace_id, event_type, created_at_utc);
            CREATE TABLE task_comments(task_id, workspace_id, comment_id, created_at_utc);
            CREATE TABLE task_post_details(comment_id, deliverable);
            CREATE TABLE task_execution_bindings(id, task_id, assignment_id, execution_id);
            CREATE TABLE execution_runs(run_id, status);
            CREATE TABLE gate_runs(gate_run_id, workspace_id, target_id, target_kind, status, created_at_utc);
            CREATE TABLE gate_check_results(gate_run_id);
            INSERT INTO workspace_tasks VALUES ('t','default','#1',6,'2026-12-27 11:00','a',null),
                ('u','other','#2',6,'2020-01-01',null,null);
        """)

    def populate(self, sql):
        with closing(sqlite3.connect(self.db)) as conn:
            conn.executescript(sql)

    def scan(self, minutes=60):
        total, rows = audit(self.db, "default", minutes, NOW)
        self.assertEqual(total, 1)
        return rows

    def post(self):
        self.populate("""
            INSERT INTO task_comments VALUES ('t','default','c','2026-12-27T11:15:00Z');
            INSERT INTO task_post_details VALUES ('c',1);
        """)

    def test_exact_threshold_and_workspace_filter(self):
        self.assertEqual(self.scan(), [])
        self.assertIn("idle_since=", self.scan(59)[0])

    def test_latest_event_handles_mixed_time_formats(self):
        self.populate("""
            INSERT INTO task_events VALUES ('t','default',6,'2026-12-27T09:15:00Z'),
                ('t','default',7,'2026-12-27 19:50:00+08:00');
        """)
        self.assertEqual(self.scan(), [])
        self.assertIn("11:50:00", self.scan(9)[0])

    def test_delivery_progress_and_reassignment(self):
        self.post()
        self.populate("INSERT INTO task_events VALUES ('t','default',7,'2026-12-27 11:20')")
        self.assertIn("delivery_without_transition", self.scan()[0])
        self.populate("INSERT INTO task_events VALUES ('t','default',6,'2026-12-27 11:30')")
        self.assertEqual(self.scan(), [])

    def test_manual_review_is_distinct_from_in_progress(self):
        self.post()
        self.populate("UPDATE workspace_tasks SET status=5")
        line, = self.scan()
        self.assertIn("review_pending", line)
        self.assertNotIn("delivery_without_transition", line)

    def test_non_delivery_and_closed(self):
        self.post()
        self.populate("UPDATE task_post_details SET deliverable=0")
        self.assertEqual(self.scan(), [])
        self.populate("UPDATE task_post_details SET deliverable=1; UPDATE workspace_tasks SET status=12")
        self.assertEqual(self.scan(1), [])

    def test_only_latest_binding_of_current_assignment(self):
        self.populate("""
            INSERT INTO execution_runs VALUES ('r1','failed'), ('r2','running');
            INSERT INTO task_execution_bindings VALUES (1,'t','a','r1'),(2,'t','a','r2'),(3,'t','old','r1');
        """)
        self.assertEqual(self.scan(), [])
        self.populate("UPDATE execution_runs SET status='failed' WHERE run_id='r2'")
        self.assertIn("run_failed=failed", self.scan()[0])
        self.populate("UPDATE execution_runs SET status='lease_lost' WHERE run_id='r2'")
        self.assertIn("run_failed=lease_lost", self.scan()[0])
        self.populate("UPDATE workspace_tasks SET status=7")
        self.assertEqual(self.scan(), [])

    def test_queue_and_later_delivery(self):
        self.post()
        self.populate("""
            UPDATE workspace_tasks SET current_gate_run_id='g';
            INSERT INTO gate_runs VALUES ('g','default','t','task','queued','2026-12-27 11:25');
        """)
        line, = self.scan()
        self.assertIn("checks=0", line)
        self.assertNotIn("delivery_without_transition", line)
        self.populate("UPDATE task_comments SET created_at_utc='2026-12-27 11:26'")
        self.assertIn("delivery_without_transition", self.scan()[0])

    def test_cli_never_modifies_database(self):
        before = self.db.read_bytes()
        for flags in ([], ["--dry-run"]):
            result = subprocess.run([sys.executable, str(SCRIPT), "--db", str(self.db), *flags],
                                    check=True, capture_output=True, text=True)
            self.assertIn("read-only", result.stdout)
            self.assertEqual(self.db.read_bytes(), before)

    def test_input_errors(self):
        missing = self.db.with_name("missing.db")
        for db, minutes in [(missing, "60"), (self.db, "0")]:
            result = subprocess.run([sys.executable, str(SCRIPT), "--db", str(db),
                                     "--idle-minutes", minutes], capture_output=True)
            self.assertEqual(result.returncode, 2)
        self.assertFalse(missing.exists())


if __name__ == "__main__":
    unittest.main()
