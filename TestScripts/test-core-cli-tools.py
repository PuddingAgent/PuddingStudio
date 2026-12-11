"""Exercise actual Git worktrees and authenticated approvals with a deterministic Codex protocol peer."""
import json
from pathlib import Path
import shutil
import subprocess
import sys
import time
from urllib.error import HTTPError
from urllib.request import Request, urlopen
from uuid import uuid4

from foundation_core_smoke import smoke


def prepare(data):
    repo = data / "workspaces" / "default"
    repo.mkdir(parents=True)
    shutil.copyfile(Path(__file__).with_name("fixtures") / "cli-app-server.cjs", repo / "app-server")
    for args in (["init"], ["add", "app-server"], ["-c", "user.name=fixture", "-c",
                  "user.email=fixture@example.test", "commit", "-m", "fixture"]):
        subprocess.run(["git", *args], cwd=repo, check=True, capture_output=True)


def verify(base, _pid, data):
    def api(path, body=None, token=None, expected=200):
        headers = {"Content-Type": "application/json", "X-Workspace-Id": "default"}
        if token:
            headers["Authorization"] = "Bearer " + token
        req = Request(base + path, headers=headers, data=json.dumps(body).encode() if body is not None else None)
        try:
            with urlopen(req, timeout=10) as res:
                assert res.status == expected, (path, res.status)
                raw = res.read()
                return json.loads(raw) if raw else None
        except HTTPError as e:
            assert e.code == expected, (path, e.code, expected)
    actor = "cli-owner"
    password = uuid4().hex + "Az9"
    admin = api("/api/bootstrap/complete", {"admin": {"userId": actor, "displayName": actor,
                "email": "owner@example.test", "password": password}})["token"]
    api("/api/users", {"userId": "other", "username": "other", "email": "other@example.test",
                       "password": password, "userType": "SimpleUser"}, admin, 201)
    other = api("/api/login/account", {"username": "other", "password": password, "type": "account"})["token"]
    node = shutil.which("node")
    turns = {}
    installs = []
    for marker in ("first", "second", "deny", "timeout", "escape"):
        agent = api("/api/workspaces/default/agents", {"name": marker, "isEnabled": True}, admin, 201)["agentId"]
        session = api("/api/sessions/main", {"workspaceId": "default", "principalKind": "agent",
                      "principalId": agent, "agentTemplateId": "global:general-assistant", "title": marker}, admin)["sessionId"]
        installs.append(dict(workspaceId="default", agentId=agent, actorId=actor, driver="codex", node=node,
                             executable=node, tools=["studio_save_note"]))
        turns[marker] = {"agent": agent, "session": session}
    (data / "config" / "studio-cli.json").write_text(json.dumps(installs), encoding="utf8")
    for marker, turn in turns.items():
        body = dict(clientRequestId=uuid4().hex, clientMessageId=uuid4().hex,
                    recipients=dict(type="agent", agentIds=[turn["agent"]]), content=[dict(type="text", text=marker)])
        path = "/api/v1/conversations/" + turn["session"] + "/turns"
        if marker == "first":
            api(path, body, other, 403)
        turn["turn"] = api(path, body, admin, 202)["turnIds"][0]
    deadline = time.monotonic() + 140
    while time.monotonic() < deadline and not all(t.get("done") for t in turns.values()):
        for marker, turn in turns.items():
            if turn.get("done"):
                continue
            session = "/api/sessions/" + turn["session"]
            events = [e for e in api(session + "/events?limit=200", token=admin)["events"] if e["turnId"] == turn["turn"]]
            asks = [e for e in events if e["type"] == "approval.requested"]
            if asks and marker != "timeout" and not turn.get("decided"):
                assert len(asks) == 1 and marker != "escape"
                decision = dict(approvalId=asks[0]["payload"]["approvalId"],
                                decision="deny" if marker == "deny" else "allow_once")
                api(session + "/decide", decision, other, 404)
                api(session + "/decide", {**decision, "decision": "always_allow"}, admin, 400)
                api(session + "/decide", decision, admin)
                api(session + "/decide", decision, admin, 409)
                turn["decided"] = True
            terminals = [e for e in events if e["type"] in {"turn.completed", "turn.failed", "turn.cancelled"}]
            if terminals:
                assert len(terminals) == 1 and terminals[0]["type"] == "turn.completed", (marker, terminals[0]["type"],terminals[0]["payload"].get("errorCode"))
                reply = terminals[0]["payload"]["reply"]
                if marker in {"first","second"}:
                    assert reply.startswith("studio-note-"), (marker, reply)
                else:
                    assert reply == ("cli.approval_timeout" if marker == "timeout" else "cli.tool_denied"), marker
                turn["done"] = True
        time.sleep(.2)
    assert all(t.get("done") for t in turns.values())
    notes = list((data / "runtime" / "cli-work").rglob("studio-note-*.txt"))
    assert sorted(f.read_text(encoding="utf8") for f in notes) == ["first", "second"]
    assert notes[0].parent != notes[1].parent and notes[0].name == notes[1].name
    assert all((f.parent / ".git").is_file() for f in notes)
    print("Two authorized writes in separate Git worktrees. Wrong actor, persistent permission, replay, denial, expiry and path escape verified.")
    turn = turns["first"]
    api("/api/v1/conversations/" + turn["session"] + "/turns",
        dict(clientRequestId=uuid4().hex, clientMessageId=uuid4().hex,
             recipients=dict(type="agent", agentIds=[turn["agent"]]), content=[dict(type="text", text="hold-for-shutdown")]),
        admin, 202)
    deadline = time.monotonic() + 20
    while time.monotonic() < deadline:
        markers = list((data / "runtime" / "cli-work").rglob("active-cli.pid"))
        if len(markers) == 1:
            (data.parent / "active-cli.pid").write_text(markers[0].read_text())
            return
        time.sleep(.2)
    raise AssertionError("Live provider did not start before Core shutdown.")


if __name__ == "__main__":
    run = Path(sys.argv[2]).resolve()
    if not smoke(Path(sys.argv[1]).resolve(strict=True), run, verify, prepare, bind_controller=True):
        sys.exit(1)
    import ctypes
    pid = int((run / "active-cli.pid").read_text())
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel.OpenProcess.restype = ctypes.c_void_p
    handle = kernel.OpenProcess(0x00100000, False, pid)  # SYNCHRONIZE
    if handle:
        try:
            assert kernel.WaitForSingleObject(ctypes.c_void_p(handle), 5000) == 0
        finally:
            kernel.CloseHandle(ctypes.c_void_p(handle))
    else:
        assert ctypes.get_last_error() == 87  # PID no longer exists.
    print("Core exit reaped the live CLI descendant.")
