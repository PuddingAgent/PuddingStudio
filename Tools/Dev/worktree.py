#!/usr/bin/env python3
"""Manage this repository's linked worktrees. See Docs/13_runbooks/Git-worktree.md."""
from __future__ import annotations

import argparse
from collections import Counter
import json
import os
from pathlib import Path
import stat
import subprocess
import sys
import time
from contextlib import contextmanager
from datetime import datetime, timezone

RECORD = "pudding-lifecycle.json"
BUSY = ("index.lock", "MERGE_HEAD", "CHERRY_PICK_HEAD", "REVERT_HEAD", "BISECT_START",
        "rebase-merge", "rebase-apply", "sequencer")
CACHES = {"node_modules", "bin", "obj"}


class Unsafe(Exception):
    pass


def git(*args, allow_one=False, strict=False):
    result = subprocess.run(
        ["git", "--no-optional-locks", "--no-replace-objects", "-c", "core.fsmonitor=false",
         "-c", "core.untrackedCache=false", *args],
        capture_output=True, env={**os.environ, "GIT_NO_LAZY_FETCH": "1"})
    if result.returncode == 1 and allow_one:
        return None
    if result.returncode or (strict and result.stderr):
        raise Unsafe(result.stderr.decode("utf-8", "replace").strip() or "Git check failed")
    return result.stdout.decode("utf-8", "surrogateescape").rstrip("\n")


def stamp(seconds=None):
    return datetime.fromtimestamp(seconds if seconds is not None else time.time(),
                                  timezone.utc).isoformat(timespec="seconds")


def inventory():
    trees = []
    for raw in git("worktree", "list", "--porcelain", "-z").split("\0\0"):
        if not raw:
            continue
        fields = dict(item.partition(" ")[::2] for item in raw.split("\0"))
        root = Path(fields["worktree"])
        trees.append(dict(path=root, branch=fields.get("branch", "").removeprefix("refs/heads/"),
                          head=fields.get("HEAD"), main=not trees, locked="locked" in fields,
                          missing="prunable" in fields or "bare" in fields))
    return trees


def pointer(file, prefix=""):
    value = file.read_text(encoding="utf-8").rstrip("\r\n")
    if not value.startswith(prefix):
        raise Unsafe("invalid Git pointer")
    return (file.parent / value[len(prefix):]).resolve(strict=True)


def admin_dir(tree, common):
    root = tree["path"]
    if tree["missing"] or not root.is_absolute() or root.resolve(strict=True) != root:
        raise Unsafe("missing, prunable or redirected")
    marker = root / ".git"
    if marker.resolve(strict=True) != marker:
        raise Unsafe("redirected .git")
    if tree["main"]:
        if marker != common:
            raise Unsafe("non-standard main worktree")
        return common
    admin = pointer(marker, "gitdir: ")
    # Never run status against an arbitrary repository found at a stale path.
    if (admin.parent != common / "worktrees" or pointer(admin / "commondir") != common
            or pointer(admin / "gitdir") != marker):
        raise Unsafe("worktree identity mismatch")
    return admin


def activity(admin):
    return max(p.stat().st_mtime_ns for p in (admin / "HEAD", admin / "logs/HEAD") if p.exists())


def metadata(admin, tree):
    try:
        data = json.loads((admin / RECORD).read_text(encoding="utf-8"))
    except FileNotFoundError:
        return {}
    if (not isinstance(data, dict) or data.get("path") != str(tree["path"])
            or data.get("branch") != tree["branch"]
            or data.get("state") not in ("active", "released", "accepted")
            or not all(isinstance(data.get(k), str) and data[k]
                       for k in ("task", "agent", "purpose", "created", "used"))):
        raise Unsafe("invalid or stale registration")
    return data


def inspect_files(root, admin, allow_caches):
    location = (f"--git-dir={admin}", f"--work-tree={root}")
    status = git(*location, "status", "--porcelain=v1", "-z", "--untracked-files=normal",
                 "--ignored=matching", "--ignore-submodules=none", "--no-renames", strict=True)
    changes = [item for item in status.split("\0") if item]
    dirty = any(not item.startswith("!! ") for item in changes)
    ignored = [item[3:] for item in changes if item.startswith("!! ")]
    blocked = []
    if any(not (allow_caches and name.endswith("/") and Path(name).name in CACHES)
           for name in ignored):
        blocked.append("ignored-files")
    if not dirty:
        entries = git(*location, "ls-files", "-v", "-z", strict=True)
        if any(item and item[0] != "H" for item in entries.split("\0")):
            blocked.append("hidden-index-entries")
    if any((admin / name).exists() for name in BUSY):
        blocked.append("git-operation")
    return dirty, len(ignored), blocked


def evaluate(tree, trees, common, args):
    root = tree["path"]
    reasons = []
    row = dict(**tree, category="orphan", reasons=reasons, merged=None, dirty=None,
               agent=None, task=None, purpose=None, state="unregistered", created=None,
               last_used=None, estimated_bytes=None)
    if tree["main"]:
        reasons.append("main")
    if Path.cwd().resolve().is_relative_to(root):
        reasons.append("current")
    if tree["locked"]:
        reasons.append("locked")
    if not tree["branch"] or tree["branch"] == "master":
        reasons.append("master" if tree["branch"] else "detached")
    if any(root in other["path"].parents for other in trees):
        reasons.append("contains-worktree")
    try:
        admin = admin_dir(tree, common)
        changed = activity(admin)
        row["last_used"] = stamp(changed / 1e9)
        if os.name == "nt":
            row["created"] = stamp(admin.stat().st_ctime)
        data = metadata(admin, tree)
        if data:
            row.update({k: data[k] for k in ("task", "agent", "purpose", "state", "created")})
            row["last_used"] = max(row["last_used"], data["used"])
        if not data or data["state"] == "active":
            reasons.append("active" if data else "unknown-owner")
        elif data.get("head") != tree["head"] or data.get("activity") != changed:
            reasons.append("changed-since-finish")
        elif time.time() - datetime.fromisoformat(data["used"]).timestamp() < args.idle_days * 86400:
            reasons.append("cooldown")
        row["dirty"], row["ignored"], blocked = inspect_files(root, admin, args.include_build_outputs)
        reasons.extend(blocked)
        if row["dirty"]:
            reasons.append("dirty")
        if git("show-ref", "--verify", "--quiet", "refs/heads/master", allow_one=True) is not None:
            row["merged"] = git("merge-base", "--is-ancestor", tree["head"],
                                "refs/heads/master", allow_one=True) is not None
        if not row["merged"] and row["state"] != "accepted":
            reasons.append("not-merged" if row["merged"] is False else "no-master")
        if row["dirty"]:
            row["category"] = "dirty"
        elif reasons:
            row["category"] = "active"
        else:
            row["category"] = "reclaimable"
    except (OSError, Unsafe, ValueError, RuntimeError) as error:
        reasons.append("inspection-failed")
        row["error"] = str(error).splitlines()[0]
    return row


def estimate(root):
    """Count singly linked files, returning None when a nested repository is found."""
    total = 0
    pending = [root]
    while pending:
        parent = pending.pop()
        with os.scandir(parent) as entries:
            for entry in entries:
                # Ignored caches can contain an unrelated clone or linked worktree.
                # Neither the parent Git status nor its worktree list will show it.
                if parent != root and entry.name.casefold() == ".git":
                    return None
                # DirEntry.stat() on Windows reports st_nlink=0 even for ordinary files.
                info = os.stat(entry.path, follow_symlinks=False)
                if getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT:
                    continue
                if stat.S_ISDIR(info.st_mode):
                    pending.append(entry.path)
                elif stat.S_ISREG(info.st_mode) and info.st_nlink == 1:
                    total += info.st_size
    return total


def target(trees, path):
    matches = [tree for tree in trees if tree["path"] == path]
    if len(matches) != 1:
        raise Unsafe(f"not a unique registered Git worktree: {path}")
    return matches[0]


def report(args, trees, common):
    rows = []
    for tree in ([target(trees, args.path)] if args.path else trees):
        row = evaluate(tree, trees, common, args)
        eligible = row["category"] == "reclaimable"
        if eligible or (args.sizes and row["merged"] and row["category"] == "active"
                        and not tree["main"] and "contains-worktree" not in row["reasons"]):
            try:
                row["estimated_bytes"] = estimate(tree["path"])
                if row["estimated_bytes"] is None:
                    row["category"] = "active"
                    row["reasons"].append("nested-repository")
            except OSError:
                row["size_incomplete"] = True
                if eligible:
                    row["category"] = "orphan"
                    row["reasons"].append("inspection-failed")
                    row["error"] = "cannot inspect all files"
        if row["category"] == "reclaimable" and args.apply:
            # Re-read ownership, HEAD, locks, nesting and files after the potentially slow walk.
            fresh = inventory()
            current = evaluate(target(fresh, tree["path"]), fresh, common, args)
            if current["category"] != "reclaimable" or any(
                    current[k] != row[k] for k in ("branch", "head", "agent", "task", "state")):
                raise Unsafe(f"worktree changed during scan: {tree['path']}")
            git("worktree", "remove", "--", str(tree["path"]))
            row["category"] = "removed"
        rows.append(row)
    return rows


@contextmanager
def exclusive(common):
    lock = common / "pudding-lifecycle.lock"
    try:
        lock.touch(exist_ok=False)
    except FileExistsError:
        raise Unsafe(f"another operation or stale lock: {lock}")
    try:
        yield
    finally:
        lock.unlink()


def write_record(admin, data):
    pending = admin / (RECORD + ".tmp")
    with pending.open("x", encoding="utf-8") as stream:
        json.dump(data, stream, ensure_ascii=False, indent=2)
    pending.replace(admin / RECORD)


def task_trees(task, trees, common):
    by_task = []
    for tree in trees[1:]:
        if tree["missing"]:
            continue
        data = metadata(admin_dir(tree, common), tree)
        if data.get("task") == task:
            by_task.append(tree)
    return by_task


def ensure(args, trees, common):
    by_task = task_trees(args.task, trees, common)
    by_branch = [t for t in trees if args.branch and t["branch"] == args.branch]
    if len(by_task) > 1 or len(by_branch) > 1 or (by_task and by_branch and by_task != by_branch):
        raise Unsafe("conflicting task/branch registrations")
    if by_task or by_branch:
        tree = (by_task or by_branch)[0]
        if args.branch and tree["branch"] != args.branch:
            raise Unsafe("task already owns a different branch")
        return tree, "reused"
    if not args.branch or not args.path or not args.purpose:
        raise Unsafe("new worktree requires --branch, --path and --purpose")
    git("check-ref-format", "--branch", args.branch)
    git("check-ref-format", f"refs/heads/{args.branch}")
    if args.branch.startswith("-") or args.branch == "master":
        raise Unsafe("invalid or reserved branch")
    if (os.path.lexists(args.path) or args.path.is_relative_to(common)
            or any(args.path.is_relative_to(t["path"]) or args.path in t["path"].parents
                   for t in trees)):
        raise Unsafe("choose a new, separate worktree directory")
    if git("show-ref", "--verify", "--quiet", f"refs/heads/{args.branch}", allow_one=True) is None:
        git("worktree", "add", "-b", args.branch, "--", str(args.path), "refs/heads/master")
    else:
        git("worktree", "add", "--", str(args.path), args.branch)
    return target(inventory(), args.path), "created"


def update(args, trees, common):
    if args.command == "ensure":
        tree, action = ensure(args, trees, common)
    else:
        tree, action = target(trees, args.path), args.command
    if tree["main"] or tree["locked"] or not tree["branch"] or tree["branch"] == "master":
        raise Unsafe("main, master, locked or detached worktree")
    admin = admin_dir(tree, common)
    data = metadata(admin, tree)
    if data:
        if action == "register" or data["agent"] != args.agent or data["task"] != args.task:
            raise Unsafe("already registered; owner or task conflict")
    elif action not in ("created", "register"):
        raise Unsafe("unregistered worktree: verify ownership and use register first")
    else:
        if action == "register" and task_trees(args.task, trees, common):
            raise Unsafe("task already has a registered worktree; reuse it with ensure")
        created = stamp(admin.stat().st_ctime) if os.name == "nt" else stamp()
        data = dict(path=str(tree["path"]), branch=tree["branch"], agent=args.agent,
                    task=args.task, purpose=args.purpose, created=created)
    if action == "finish":
        data.update(state="accepted" if args.accepted else "released",
                    head=tree["head"], activity=activity(admin))
    else:
        data["state"] = "active"
        data.pop("head", None)
        data.pop("activity", None)
    data["used"] = stamp()
    write_record(admin, data)
    return [dict(action=action, **data)]


def parse_args():
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    commands = parser.add_subparsers(dest="command", required=True)
    for cmd in ("list", "reclaim", "register", "ensure", "finish"):
        sub = commands.add_parser(cmd, allow_abbrev=False)
        sub.add_argument("--path", type=Path, required=cmd in ("finish", "register"))
        sub.add_argument("--json", action="store_true")
        if cmd in ("list", "reclaim"):
            sub.add_argument("--idle-days", type=int, default=0)
            sub.add_argument("--include-build-outputs", action="store_true")
            sub.add_argument("--sizes", action="store_true", help="also estimate merged, protected trees")
            sub.set_defaults(apply=False)
            if cmd == "reclaim":
                mode = sub.add_mutually_exclusive_group(required=True)
                mode.add_argument("--dry-run", action="store_true")
                mode.add_argument("--apply", action="store_true")
        else:
            sub.add_argument("--agent", required=True)
            sub.add_argument("--task", required=True)
            if cmd == "ensure":
                sub.add_argument("--branch")
            if cmd == "finish":
                sub.add_argument("--accepted", action="store_true")
            else:
                sub.add_argument("--purpose", required=cmd == "register")
    args = parser.parse_args()
    if getattr(args, "idle_days", 0) < 0 or any(
            isinstance(v, str) and not v.strip() for v in vars(args).values()):
        parser.error("empty parameter or negative idle period")
    if args.path:
        args.path = args.path.resolve()
    return args


def main():
    args = parse_args()
    if any(key in os.environ for key in ("GIT_DIR", "GIT_COMMON_DIR", "GIT_WORK_TREE",
                                          "GIT_INDEX_FILE", "GIT_OBJECT_DIRECTORY")):
        raise Unsafe("unset Git repository overrides first")
    common = Path(git("rev-parse", "--path-format=absolute", "--git-common-dir")).resolve(strict=True)
    if args.command in ("list", "reclaim") and not args.apply:
        rows = report(args, inventory(), common)
    else:
        with exclusive(common):
            if args.command == "reclaim":
                rows = report(args, inventory(), common)
            else:
                rows = update(args, inventory(), common)
    if args.json:
        print(json.dumps(rows, default=str, ensure_ascii=False, indent=2))
    else:
        for row in rows:
            if "action" in row:
                print(row["action"], row["branch"], row["path"], row["state"])
            else:
                print(row["category"], row["branch"] or "(detached)", row["path"],
                      f"owner={row['agent']}/{row['task']} state={row['state']}",
                      f"merged={row['merged']} dirty={row['dirty']} last={row['last_used']}",
                      f"bytes={row['estimated_bytes']}", ",".join(row["reasons"]), row.get("error", ""))
        if args.command in ("list", "reclaim"):
            counts = Counter(r["category"] for r in rows)
            planned = [r for r in rows if r["category"] in ("reclaimable", "removed")]
            size = sum(r["estimated_bytes"] or 0 for r in planned)
            print(f"total={len(rows)}", *(f"{k}={v}" for k, v in sorted(counts.items())),
                  f"estimated_bytes={size}", "incomplete" if any(r.get("size_incomplete") for r in planned) else "")
    return int(any("inspection-failed" in row.get("reasons", []) for row in rows))


if __name__ == "__main__":
    try:
        sys.exit(main())
    except (Unsafe, OSError, ValueError, RuntimeError) as exc:
        sys.exit(f"worktree: {exc}")
