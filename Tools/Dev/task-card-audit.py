#!/usr/bin/env python3
"""Read-only task handoff audit. Uses Python 3.10+ and the platform SQLite schema."""
import argparse
import sqlite3
from contextlib import closing
from datetime import datetime, timedelta, timezone
from pathlib import Path

# Source/PuddingCore/Tasks/WorkspaceTaskModels.cs
OPEN = ("Backlog", "Ready", "Deferred", "Reserved", "Assigned", "NeedsReview",
        "InProgress", "Blocked")

# Compare UTC instants, not TEXT: EF and importers use both ' ' and 'T'.
# Only state transitions supersede a delivery. An edit or progress event does not.
SQL = """
WITH events AS (
    SELECT task_id, max(julianday(created_at_utc)) AS last_event,
           max(CASE WHEN event_type IN (0,2,3,4,5,6,8,9,10,11,12,13,14,18)
                    THEN julianday(created_at_utc) END) AS transition
    FROM task_events WHERE workspace_id=:ws GROUP BY task_id
), posts AS (
    SELECT c.task_id, max(julianday(c.created_at_utc)) AS delivered
    FROM task_comments c JOIN task_post_details d USING(comment_id)
    WHERE c.workspace_id=:ws AND d.deliverable=1 GROUP BY c.task_id
)
SELECT t.display_key, t.task_id, t.status, r.status AS execution, g.status AS gate,
       datetime(coalesce(e.last_event, julianday(t.updated_at_utc))) AS last_event,
       julianday(:now) - coalesce(e.last_event, julianday(t.updated_at_utc)) AS idle_days,
       datetime(p.delivered) AS delivered,
       p.delivered >= coalesce(e.transition,0) AND
         (g.gate_run_id IS NULL OR p.delivered > julianday(g.created_at_utc)) AS unsubmitted,
       datetime(g.created_at_utc) AS queued_at,
       (SELECT count(*) FROM gate_check_results x WHERE x.gate_run_id=g.gate_run_id) AS checks
FROM workspace_tasks t
LEFT JOIN events e USING(task_id)
LEFT JOIN posts p USING(task_id)
LEFT JOIN task_execution_bindings b ON b.id=(
    SELECT max(id) FROM task_execution_bindings
    WHERE task_id=t.task_id AND assignment_id=t.active_assignment_id)
LEFT JOIN execution_runs r ON r.run_id=b.execution_id
LEFT JOIN gate_runs g ON g.gate_run_id=t.current_gate_run_id AND g.workspace_id=t.workspace_id
    AND g.target_id=t.task_id AND g.target_kind='task' AND g.status NOT IN ('superseded','settled')
WHERE t.workspace_id=:ws AND t.status BETWEEN 0 AND 7
ORDER BY t.display_key, t.task_id
"""


def audit(db, workspace, minutes, now):
    with closing(sqlite3.connect(db.resolve(strict=True).as_uri() + "?mode=ro", uri=True)) as conn:
        conn.row_factory = sqlite3.Row
        conn.execute("PRAGMA query_only=ON")
        conn.execute("BEGIN")
        total = conn.execute("SELECT count(*) FROM workspace_tasks WHERE workspace_id=?",
                             (workspace,)).fetchone()[0]
        if not total:
            raise ValueError("No tasks in requested workspace. Check --db and --workspace.")
        rows = conn.execute(SQL, {"ws": workspace, "now": now.isoformat()}).fetchall()

    findings = []
    for row in rows:
        state = OPEN[row["status"]]
        key = row["display_key"] or row["task_id"]
        reasons = []
        if row["unsubmitted"]:
            # NeedsReview may be entered via TaskUpdated, which also records edits.
            label = "review_pending" if state == "NeedsReview" else "delivery_without_transition"
            reasons.append(f"{label}={row['delivered']}")
        if state == "InProgress":
            if row["idle_days"] is None:
                raise ValueError(f"Invalid event time for {key}")
            idle = timedelta(days=row["idle_days"])
            if round(idle.total_seconds(), 3) > minutes * 60:
                reasons.append(f"idle_since={row['last_event']}")
            if row["execution"] in ("failed", "lease_lost"):
                reasons.append(f"run_failed={row['execution']}")
        if row["gate"] == "queued":
            reasons.append(f"queued_since={row['queued_at']} checks={row['checks']}")
        if reasons:
            findings.append(f"{key} {state} " + " | ".join(reasons))
    return total, findings


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--db", type=Path, required=True, help="Path to pudding_platform.db")
    parser.add_argument("--workspace", default="default")
    parser.add_argument("--idle-minutes", type=int, default=60)
    parser.add_argument("--dry-run", action="store_true", help="Read-only, also the default")
    args = parser.parse_args()
    if args.idle_minutes <= 0:
        parser.error("--idle-minutes must be positive")
    now = datetime.now(timezone.utc)
    try:
        total, findings = audit(args.db, args.workspace, args.idle_minutes, now)
    except (OSError, ValueError, sqlite3.Error) as exc:
        parser.error(str(exc))
    print(f"read-only UTC={now.isoformat(timespec='seconds')} workspace={args.workspace} "
          f"tasks={total} idle_minutes={args.idle_minutes} flagged={len(findings)}")
    for line in findings:
        print(line)


if __name__ == "__main__":
    main()
