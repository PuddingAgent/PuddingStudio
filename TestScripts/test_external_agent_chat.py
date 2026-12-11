"""Exercise native chat against two external adapter connections in a fresh Core."""
import argparse
import json
import uuid
from pathlib import Path
from urllib.error import HTTPError
from urllib.request import ProxyHandler, Request, build_opener

from foundation_core_smoke import smoke


def configure(data):
    config = data / "config" / "system.json"
    config.parent.mkdir(parents=True, exist_ok=True)
    config.write_text(json.dumps({"externalTaskApi": {"enabled": True}}), encoding="utf-8")


def verify(base, _pid, _data):
    http = build_opener(ProxyHandler({}))

    def call(method, path, *, token=None, body=None, expected=(200,)):
        headers = {"Content-Type": "application/json"}
        if token:
            headers["Authorization"] = "Bearer " + token
        payload = None if body is None else json.dumps(body).encode()
        request = Request(base + path, payload, headers, method=method)
        try:
            response = http.open(request, timeout=15)
        except HTTPError as error:
            response = error
        with response:
            if response.status not in expected:
                raise AssertionError(f"{method} {path.split('?')[0]} returned {response.status}, expected {expected}")
            data = response.read()
            return json.loads(data) if data else None

    def user(name):
        return {"userId": name, "username": name, "email": name + "@example.test",
                "password": "T9a" + uuid.uuid4().hex, "userType": "Admin"}

    admin = call("POST", "/api/bootstrap/complete", body={"admin": user("fixture")})["token"]
    other_user = user("observer")
    call("POST", "/api/users", token=admin, body=other_user, expected=(200, 201))
    other = call("POST", "/api/login/account", body={
        "username": other_user["username"], "password": other_user["password"], "type": "account"})["token"]
    reader = {**user("reader"), "userType": "SimpleUser"}
    call("POST", "/api/users", token=admin, body=reader, expected=(200, 201))
    reader_token = call("POST", "/api/login/account", body={
        "username": reader["username"], "password": reader["password"], "type": "account"})["token"]
    external = "/api/external/v1/agent-adapters"
    contacts = "/api/workspaces/default/external-chats"

    def register(name):
        credential = call("POST", "/api/admin/agent-adapters", token=admin,
                          body={"workspaceId": "default", "name": name}, expected=(201,))
        token = "pdt_v1_" + credential["ak"] + "." + credential["sk"]
        lease = call("POST", external + "/register", token=token, body={})
        return credential["agentId"], token, lease["leaseId"]

    agent, token, lease = register("first")
    _, peer_token, peer_lease = register("peer")
    assert any(c["agentId"] == agent and c["online"] for c in call("GET", contacts, token=admin))
    call("GET", "/api/workspaces/missing/external-chats", token=admin, expected=(403,))
    call("GET", contacts, token=reader_token, expected=(403,))
    turns = contacts + "/" + agent + "/turns"
    call("GET", turns, expected=(401,))
    call("POST", external + "/disconnect", token=token, body={"leaseId": lease}, expected=(204,))
    assert not next(c["online"] for c in call("GET", contacts, token=admin) if c["agentId"] == agent)
    body = {"operationId": str(uuid.uuid4()), "text": "fixture question"}
    call("POST", turns, token=reader_token, body=body, expected=(403,))
    message = call("POST", turns, token=admin, body=body, expected=(202,))["messageId"]
    assert call("POST", turns, token=admin, body=body, expected=(202,))["messageId"] == message
    call("POST", turns, token=admin, body={**body, "text": "different"}, expected=(409,))
    assert call("GET", turns, token=other)["items"] == []
    assert len(call("GET", turns, token=admin)["items"]) == 1
    lease = call("POST", external + "/register", token=token, body={})["leaseId"]
    inbox = call("GET", external + "/inbox?leaseId=" + lease, token=token)["items"]
    assert [(t["messageId"], t["kind"], t["fromKind"]) for t in inbox] == [(message, "delegation", "user")]
    assert inbox[0]["conversationId"]
    endpoint = external + "/delegations/" + message + "/result"
    reply = {"state": "completed", "turnId": "fixture-turn", "text": "fixture reply"}
    call("PUT", endpoint, token=peer_token, body={**reply, "leaseId": peer_lease}, expected=(404,))
    for _ in range(2):
        call("PUT", endpoint, token=token, body={**reply, "leaseId": lease})
    call("PUT", endpoint, token=token, body={**reply, "leaseId": lease, "text": "changed"}, expected=(409,))
    history = call("GET", turns, token=admin)["items"]
    assert [(t["messageId"], t["reply"], t["state"]) for t in history] == [(message, "fixture reply", "completed")]
    assert call("GET", turns, token=other)["items"] == []
    assert call("GET", turns + "?before=" + str(history[0]["sequence"]), token=admin)["items"] == []


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("executable", type=Path)
    parser.add_argument("run", type=Path, help="new directory for the isolated DataRoot and logs")
    args = parser.parse_args()
    raise SystemExit(0 if smoke(args.executable.resolve(strict=True), args.run.resolve(), verify, configure) else 1)
