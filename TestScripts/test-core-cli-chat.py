"""Exercise the three installed clients against an isolated Core and the user's vendor accounts."""
from pathlib import Path
import shutil
import sqlite3
import subprocess
import sys

from foundation_core_smoke import smoke


def verify(url, _pid, data):
    node = shutil.which("node")
    codex = shutil.which("codex.exe")
    assert node and codex, "Install Node.js 24+ and Codex CLI before running this test."
    subprocess.run([node, str(Path(__file__).with_suffix(".mjs")), url, str(data), node, codex],
                   check=True, timeout=600)
    dbfile = data / "databases" / "pudding_platform.db"
    with sqlite3.connect(dbfile.as_uri() + "?mode=ro", uri=True) as db:
        rows = db.execute("""SELECT json_extract(c.execution_provider_json,'$.ProviderId'),count(*)
            FROM chat_execution_commands c JOIN conversation_events e ON e.command_id=c.command_id
            JOIN event_outbox o ON o.business_ref=e.event_id
            WHERE e.type='turn.completed' GROUP BY 1""").fetchall()
        assert sorted(rows) == [("cli:antigravity", 1), ("cli:codex", 1), ("cli:dsh", 1)], rows


if __name__ == "__main__":
    sys.exit(0 if smoke(Path(sys.argv[1]).resolve(strict=True), Path(sys.argv[2]).resolve(), verify,
                        bind_controller=True, local_cli_login=True) else 1)
