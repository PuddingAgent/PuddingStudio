"""Start a private Core and verify grant checks, rollback and actual credential replacement with a local protocol peer."""
import json
import os
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
import secrets
import shutil
import sqlite3
import subprocess
import sys
import tempfile
from threading import Thread
import time
from urllib.error import HTTPError
from urllib.request import Request, urlopen
from uuid import uuid4

from foundation_core_smoke import smoke


def prepare(data):
    repo = data / "workspaces" / "default"
    repo.mkdir(parents=True)
    shutil.copyfile(Path(__file__).with_name("fixtures") / "cli-account-app-server.cjs", repo / "app-server")
    (repo / "fixture-profile-path").write_text(str(data.parent / "provider-profile.json"), encoding="utf8")
    for args in (["init"], ["add", "."], ["-c", "user.name=fixture", "-c", "user.email=fixture@example.test",
                                         "commit", "-m", "CLI fixture"]):
        subprocess.run(["git", *args], cwd=repo, check=True, capture_output=True)


def verify(base, _pid, data):
    def api(path, token=None, body=None, status=200):
        req = Request(base + path, headers={"Authorization": "Bearer " + (token or ""), "Content-Type": "application/json",
                                           "X-Workspace-Id": "default"},
                      data=json.dumps(body).encode() if body is not None else None)
        try:
            with urlopen(req, timeout=20) as res:
                assert res.status == status, (path, res.status, status)
                return json.load(res)
        except HTTPError as exc:
            assert exc.code == status, (path, exc.code, status)

    owner = "cli-owner"
    password = secrets.token_urlsafe(24) + "Az9"
    admin = api("/api/bootstrap/complete", body={"admin": {"userId": owner, "displayName": owner,
                "email": "owner@example.test", "password": password}})["token"]
    api("/api/users", admin, {"userId": "member", "username": "member", "email": "member@example.test",
                             "password": password, "userType": "SimpleUser"}, 201)
    api("/api/workspaces/default/members", admin, {"userId": "member", "accessLevel": "Write"})
    other = api("/api/login/account", body={"username": "member", "password": password, "type": "account"})["token"]
    root = "/api/workspaces/default/agents"
    config = data / "config" / "studio-cli.json"
    node = shutil.which("node")
    install = dict(workspaceId="default", installationId="desk", actorId=owner, driver="codex",
                   executable=node, node=node, tools=["studio_save_note"])
    config.write_text(json.dumps([install]), encoding="utf8")
    discovery = "/api/studio/cli-discovery?workspaceId=default"
    tools = {t["driver"]: t for t in api(discovery, admin)}
    assert tools["dsh"]["installed"] and tools["dsh"]["canEnable"] and not tools["dsh"]["installations"]
    assert not tools["claude"]["supported"]
    assert all(not t["canEnable"] for t in api(discovery, other))
    quick = dict(name="DSH 助手", localCliDriver="dsh")
    api(root, other, {**quick, "canEnableLocalCli": True, "actorId": owner}, 403)
    api(root, admin, {**quick, "localCliDriver": "claude"}, 400)
    assert [i["installationId"] for i in api(root + "/cli-installations", admin)] == ["desk"]
    assert api(root + "/cli-installations", other) == []
    request = dict(name="CLI", description="role-marker", sourceTemplateId="global:general-assistant",
                   cliInstallationId="desk")
    def files():
        roots = (data / "agents", data / "workspaces" / "default" / "agents")
        return [set(p.name for p in r.iterdir()) if r.exists() else set() for r in roots]
    before = files()
    api(root, other, {**request, "actorId": owner}, 403)
    api(root, admin, {**request, "cliInstallationId": "missing"}, 403)
    assert files() == before
    builtin = api(root, admin, {"name": "builtin", "sourceTemplateId": request["sourceTemplateId"]}, 201)
    # Force a late failure after the manifest, Markdown and workspace ref have been written.
    before = files()
    for database in (data / "databases").glob("*.db"):
        with sqlite3.connect(database) as db:
            if not db.execute("SELECT 1 FROM sqlite_master WHERE type='table' AND name='Libraries'").fetchone():
                continue
            count = db.execute("SELECT COUNT(*) FROM Libraries").fetchone()
            db.execute("CREATE TRIGGER reject_test_library BEFORE INSERT ON Libraries BEGIN SELECT RAISE(ABORT, 'fixture'); END")
            db.commit()
            try:
                api(root, admin, request, 500)
                api(root, admin, quick, 500)
                assert not next(t for t in api(discovery, admin) if t["driver"] == "dsh")["installations"]
                assert files() == before and db.execute("SELECT COUNT(*) FROM Libraries").fetchone() == count
            finally:
                db.execute("DROP TRIGGER reject_test_library")
            break
    else:
        raise AssertionError("Missing memory library database")

    activated = api(root, admin, quick, 201)
    again = api(root, admin, quick, 201)
    assert activated["agentId"] != again["agentId"] and activated["cliInstallationId"] == again["cliInstallationId"]
    assert api(root + "/" + activated["agentId"], admin)["cliDriver"] == "dsh"
    assert len(next(t for t in api(discovery, admin) if t["driver"] == "dsh")["installations"]) == 1
    agent = api(root, admin, request, 201)
    aid = agent["agentId"]
    assert aid != builtin["agentId"] and agent["sourceTemplateId"] == builtin["sourceTemplateId"]
    def main():
        return api("/api/sessions/main", admin, dict(workspaceId="default", principalKind="agent", principalId=aid,
                   agentTemplateId=agent["sourceTemplateId"], title="CLI"))["sessionId"]
    session = main()
    def turn(expected, query="check"):
        command = dict(clientRequestId=uuid4().hex, clientMessageId=uuid4().hex,
                       recipients=dict(type="agent", agentIds=[aid]), content=[dict(type="text", text=query)])
        tid = api("/api/v1/conversations/" + session + "/turns", admin, command, 202)["turnIds"][0]
        deadline = time.monotonic() + 60
        while time.monotonic() < deadline:
            events = [e for e in api("/api/sessions/" + session + "/events?limit=150", admin)["events"] if e["turnId"] == tid]
            terminal = [e for e in events if e["type"] in ("turn.failed", "turn.completed", "turn.cancelled")]
            if terminal:
                assert len(terminal) == 1
                p = terminal[0]["payload"]
                assert p.get("reply") == expected or p.get("errorCode") == expected, (terminal[0]["type"], p.get("errorCode"))
                return
            time.sleep(.25)
        raise AssertionError("CLI turn timed out")

    current = secrets.token_urlsafe(32)
    class Account(BaseHTTPRequestHandler):
        def do_GET(self):
            self.send_response(200 if self.headers.get("Authorization") == "Bearer " + current else 401)
            self.end_headers()
        def log_message(self, *_args):
            pass
    with ThreadingHTTPServer(("127.0.0.1", 0), Account) as server:
        Thread(target=server.serve_forever, daemon=True).start()
        profile = data.parent / "provider-profile.json"
        def login():
            profile.write_text(json.dumps(dict(endpoint=f"http://127.0.0.1:{server.server_port}", key=current)), encoding="utf8")
        try:
            login()
            turn("role-ok")
            peer = api(root, admin, {**request, "name": "peer"}, 201)["agentId"]
            # Same installation ID can legitimately appear in different actor scopes.
            sibling = "cli-peer-other"
            api("/api/workspaces", admin, dict(workspaceId=sibling, teamId=api("/api/workspaces/default", admin)["teamId"],
                name="Other CLI workspace", companyAccessPolicy="None", teamAccessPolicy="None"), 201)
            config.write_text(json.dumps([install, {**install, "actorId": "member"},
                {**install, "workspaceId": sibling}]), encoding="utf8")
            foreign = api(root, other, {**request, "name": "foreign"}, 201)["agentId"]
            outside = api("/api/workspaces/" + sibling + "/agents", admin, request, 201)["agentId"]
            disabled = api(root, admin, {**request, "name": "disabled", "isEnabled": False}, 201)["agentId"]
            allowed = sorted([peer, activated["agentId"], again["agentId"]])
            turn(",".join(allowed), "fixture-directory")
            for denied in (foreign, disabled, builtin["agentId"], aid, outside):
                turn("cli.peer_denied", "fixture-send:" + denied)
            for action, sent, response in (("send", "fixture-private-message", "fixture-reply"),
                                          ("fail", "fixture-fail-recipient", "对方本轮执行失败，未返回回复。")):
                turn("已发送给 peer：" + sent, "fixture-" + action + ":" + peer)
                for _ in range(120):
                    notices = [e for e in api("/api/sessions/" + session + "/events?limit=200", admin)["events"]
                               if e["type"] == "message.created" and response in e["payload"].get("content", "")]
                    if notices:
                        assert len(notices) == 1 and json.loads(notices[0]["payload"]["content"])["from"]["id"] == peer
                        break
                    time.sleep(.25)
                else:
                    raise AssertionError("Missing peer receipt in sender's conversation")
            current = secrets.token_urlsafe(32)
            turn("cli.auth_required")
            login()
            turn("role-ok")
        finally:
            server.shutdown()
            profile.unlink(missing_ok=True)
    assert main() == session
    saved = api(root + "/" + aid, admin)
    assert (saved["agentId"], saved["mainSessionId"], saved["cliInstallationId"]) == (aid, session, "desk")
    config.write_text("[]", encoding="utf8")
    api("/api/v1/conversations/" + session + "/turns", admin,
        dict(clientRequestId=uuid4().hex, clientMessageId=uuid4().hex, recipients=dict(type="agent", agentIds=[aid]),
             content=[dict(type="text", text="revoked")]), 403)
    print("PASS owner/workspace grants, failed creation rollback, role delivery and credential rotation with stable agent/session")


if __name__ == "__main__":
    with tempfile.TemporaryDirectory(prefix="studio-cli-discovery-") as directory:
        shutil.copyfile(shutil.which("node"), Path(directory) / ("dsh.exe" if os.name == "nt" else "dsh"))
        os.environ["PATH"] = directory + os.pathsep + os.environ["PATH"]
        sys.exit(0 if smoke(Path(sys.argv[1]).resolve(strict=True), Path(sys.argv[2]).resolve(),
                            verify, prepare, bind_controller=True) else 1)
