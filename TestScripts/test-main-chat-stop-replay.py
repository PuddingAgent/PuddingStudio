"""Run Main Chat and Workflow acceptance against a fresh local Core and a loopback model."""
import hashlib
from pathlib import Path
import sqlite3
import subprocess
import sys

from foundation_core_smoke import smoke


def verify(url, _pid, data):
    browser = Path(__file__).with_name("test-main-chat-stop-replay.mjs")
    subprocess.run(["node", str(browser), url], check=True, timeout=180)
    with sqlite3.connect((data / "databases" / "pudding_platform.db").as_uri() + "?mode=ro", uri=True) as db:
        charges = db.execute("SELECT TotalTokens FROM TokenUsageEvents WHERE ModelId='fixture'").fetchall()
        assert charges == [(7,)], charges
        ledger = db.execute("""
            SELECT e.payload, f.payload_hash, e.type, f.kind FROM conversation_events e
            LEFT JOIN event_outbox f ON f.business_ref=e.event_id AND f.workspace_id=e.workspace_id
            WHERE e.workspace_id='default'
        """).fetchall()
        assert ledger
        for payload, digest, event_type, kind in ledger:
            assert event_type == kind and hashlib.sha256(payload.encode()).hexdigest() == digest
        print(f"Verified {len(ledger)} committed ledger/outbox pairs and one 7-token model call.")


if __name__ == "__main__":
    executable = Path(sys.argv[1]).resolve(strict=True)
    run = Path(sys.argv[2]).resolve()
    sys.exit(0 if smoke(executable, run, verify, bind_controller=True) else 1)
