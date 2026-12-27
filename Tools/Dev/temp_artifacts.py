"""Private scratch directories for a Git worktree. Default operation is read-only."""
import argparse
from contextlib import ExitStack, nullcontext
from datetime import datetime, timedelta, timezone
import json
import os
from pathlib import Path
import re
import shutil
import stat
import sys
import tempfile

sys.dont_write_bytecode = True
from artifact_inventory import redirected, survey
from worktree import BUSY, Unsafe, admin_dir, exclusive, git, inventory

RECORD = "pudding-temp-artifacts.json"
OUTPUTS = {".dll", ".pdb", ".obj", ".lib", ".exp", ".tmp", ".cache", ".bin", ".ilk"}
NAME = re.compile(r"[A-Za-z0-9][A-Za-z0-9_-]{0,95}")


def now():
    return datetime.now(timezone.utc)


def directory(path):
    info = path.lstat()
    if redirected(info) or not stat.S_ISDIR(info.st_mode) or path.resolve(strict=True) != path:
        raise Unsafe("redirected-or-invalid-directory")
    return [info.st_dev, info.st_ino]


def target(root, task, run):
    for name in (task, run):
        if not NAME.fullmatch(name) or re.fullmatch(r"con|prn|aux|nul|com[0-9]|lpt[0-9]", name, re.I):
            raise Unsafe("invalid task or run identifier")
    return root / ".work" / task / run


def check_parent(parent):
    directory(parent)
    try:
        (parent / ".git").lstat()
    except FileNotFoundError:
        return
    raise Unsafe("nested-repository")


def identity(root, path):
    for parent in (root / ".work", path.parent):
        check_parent(parent)
    return [directory(p) for p in (root, root / ".work", path.parent, path)]


def read_records(root, file):
    try:
        info = file.lstat()
    except FileNotFoundError:
        return []
    if redirected(info) or not stat.S_ISREG(info.st_mode) or info.st_nlink != 1:
        raise Unsafe("invalid registry file")
    data = json.loads(file.read_text(encoding="utf-8"))
    if data["schema"] != 1 or data["root"] != str(root) or not isinstance(data["entries"], list):
        raise Unsafe("registry mismatch")
    paths = set()
    for item in data["entries"]:
        path = target(root, item["task"], item["run"])
        if (str(path) != item["path"] or path in paths
                or item["state"] not in ("active", "released", "accepted")
                or type(item["deletable"]) is not bool
                or datetime.fromisoformat(item["expires"]).tzinfo is None):
            raise Unsafe("invalid registration")
        paths.add(path)
    return data["entries"]


def save(root, file, records):
    with tempfile.NamedTemporaryFile(mode="w", encoding="utf-8", delete=False, dir=file.parent) as out:
        json.dump(dict(schema=1, root=str(root), entries=records), out, ensure_ascii=False, indent=2)
        out.flush()
        os.fsync(out.fileno())
    os.replace(out.name, file)


def register(args, root, records):
    path = target(root, args.task, args.run)
    if any(Path(r["path"]) == path for r in records):
        raise Unsafe("already registered")
    if not args.agent.strip() or not args.purpose.strip() or not 0 <= args.ttl_hours <= 87600:
        raise Unsafe("invalid owner, purpose or TTL")
    for parent in (root / ".work", path.parent):
        parent.mkdir(exist_ok=True)
        check_parent(parent)
    # Never adopt an existing directory, even if empty or Git-ignored.
    path.mkdir()
    created = now()
    row = dict(path=str(path), identity=identity(root, path), agent=args.agent,
               task=args.task, run=args.run, purpose=args.purpose, created=created.isoformat(),
               expires=(created + timedelta(hours=args.ttl_hours)).isoformat(),
               bytes=0, deletable=args.deletable, state="active")
    records.append(row)
    return row


def snapshot(root, row):
    path = Path(row["path"])
    if identity(root, path) != row["identity"]:
        raise Unsafe("directory-replaced")
    pending, entries, size = [path], {}, 0
    while pending:
        for child in pending.pop().iterdir():
            info = child.lstat()
            name = child.name.casefold()
            if (redirected(info) or name.startswith(".") or name.endswith((".", " "))
                    or re.search(r"(^|[._-])(logs?\d*|db\d*|sqlite\d*|wal|shm|journal|databases?|secrets?|lock)([._-]|$)", name)):
                raise Unsafe("protected-file-or-link")
            folder = stat.S_ISDIR(info.st_mode)
            if not folder and not info.st_mode & stat.S_IWRITE:
                raise Unsafe("read-only-output")
            if folder:
                pending.append(child)
            elif (not stat.S_ISREG(info.st_mode) or info.st_nlink != 1
                  or child.suffix.casefold() not in OUTPUTS):
                raise Unsafe("unknown-output-or-hardlink")
            else:
                size += info.st_size
            entries[child.relative_to(path).as_posix()] = [
                folder, info.st_dev, info.st_ino, info.st_size, info.st_mtime_ns, info.st_ctime_ns]
    return entries, size


def finish(args, root, records):
    path = target(root, args.task, args.run)
    row = next((r for r in records if r["path"] == str(path)), None)
    if not row or row["agent"] != args.agent or row["state"] != "active":
        raise Unsafe("owner mismatch or not active")
    row["files"], row["bytes"] = snapshot(root, row)
    row["state"] = "accepted" if args.accepted else "released"
    row["finished"] = now().isoformat()
    return row


def git_guard(root, admin, path):
    if any((admin / name).exists() for name in (*BUSY, "locked")):
        raise Unsafe("git-busy-or-locked")
    if git("status", "--porcelain=v1", "-z", "--untracked-files=normal",
           "--ignore-submodules=none", strict=True):
        raise Unsafe("dirty-worktree")
    rel = path.relative_to(root).as_posix()
    if git("ls-files", "-z", "--", rel, strict=True):
        raise Unsafe("tracked-content")
    if git("check-ignore", "--", rel + "/", allow_one=True, strict=True) is None:
        raise Unsafe("not-ignored")
    if any(t["path"].is_relative_to(path) for t in inventory()):
        raise Unsafe("nested-worktree")


def inspect_output(root, admin, row, apply):
    if not row["deletable"]:
        raise Unsafe("retained")
    if row["state"] == "active":
        raise Unsafe("active")
    if row["state"] == "released" and now() < datetime.fromisoformat(row["expires"]):
        raise Unsafe("unexpired")
    path = Path(row["path"])
    git_guard(root, admin, path)
    entries, size = snapshot(root, row)
    if entries != row["files"] or size != row["bytes"]:
        raise Unsafe("changed-since-finish")
    if os.name != "nt":
        raise Unsafe("requires-windows-exclusive-handles")
    from artifact_handles import hold, dispose
    with ExitStack() as stack:
        # Pin parents against renaming, then open ALL outputs before marking any for deletion.
        for parent in (root / ".work", path.parent):
            hold(stack, parent, parent_only=True)
        handles = [hold(stack, path, folder=True)]
        for name, info in sorted(entries.items()):
            handles.append(hold(stack, path / name, folder=info[0]))
        if snapshot(root, row) != (entries, size):
            raise Unsafe("changed-during-check")
        if apply:
            git_guard(root, admin, path)
            for handle in reversed(handles):
                dispose(handle)
    if apply and path.exists():
        raise Unsafe("removal-incomplete")
    return size


def reclaim(args, root, admin, records, file):
    results = []
    total = 0
    failed = False
    for row in records[:]:
        if args.task is not None and args.task != row["task"]:
            continue
        if args.run is not None and args.run != row["run"]:
            continue
        result = dict(path=row["path"], bytes=row["bytes"], status="skipped")
        try:
            size = inspect_output(root, admin, row, args.apply)
            if args.apply:
                records.remove(row)
                save(root, file, records)
            result["status"] = "removed" if args.apply else "candidate"
            total += size
        except (Unsafe, OSError, ValueError, RuntimeError) as error:
            result["reason"] = str(error)
            failed |= isinstance(error, OSError)
        results.append(result)
    return dict(dry_run=not args.apply, results=results, total_bytes=total, errors=failed)


def parse_args():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    for command in ("register", "finish", "list", "reclaim", "scan", "guard"):
        sub = commands.add_parser(command, allow_abbrev=False)
        if command in ("register", "finish", "reclaim"):
            for option in ("--task", "--run"):
                sub.add_argument(option, required=command != "reclaim")
        if command in ("register", "finish"):
            sub.add_argument("--agent", required=True)
        if command == "register":
            sub.add_argument("--purpose", required=True)
            sub.add_argument("--ttl-hours", type=int, default=168)
            sub.add_argument("--deletable", action="store_true")
        if command == "finish":
            sub.add_argument("--accepted", action="store_true")
        if command == "reclaim":
            mode = sub.add_mutually_exclusive_group()
            mode.add_argument("--dry-run", action="store_true")
            mode.add_argument("--apply", action="store_true")
        if command == "guard":
            sub.add_argument("--min-free-gib", type=int, default=60)
        if command == "scan":
            sub.add_argument("--top", type=int, default=20)
    args = parser.parse_args()
    for option in ("task", "run"):
        value = getattr(args, option, None)
        if value is not None and not NAME.fullmatch(value):
            parser.error(f"invalid --{option} identifier")
    if getattr(args, "run", None) is not None and not args.task:
        parser.error("--run requires --task")
    if getattr(args, "min_free_gib", 0) < 0 or getattr(args, "top", 1) < 0:
        parser.error("negative threshold or limit")
    return args


def public(row):
    return {k: v for k, v in row.items() if k not in {"files", "identity"}}


def main(args):
    if any(k in os.environ for k in ("GIT_DIR", "GIT_COMMON_DIR", "GIT_WORK_TREE",
                                      "GIT_INDEX_FILE", "GIT_OBJECT_DIRECTORY")):
        raise Unsafe("unset Git repository overrides first")
    root = Path(git("rev-parse", "--show-toplevel"))
    if Path.cwd().resolve() != root:
        raise Unsafe("run at worktree root")
    if args.command == "scan":
        data = survey()
        rows = data["directories"]
        data.update(count=len(rows), bytes=sum(r["bytes"] for r in rows),
                    directories=rows[:args.top] if args.top else rows)
        return data
    common = Path(git("rev-parse", "--path-format=absolute", "--git-common-dir")).resolve(strict=True)
    writing = args.command in ("register", "finish") or getattr(args, "apply", False)
    with exclusive(common) if writing else nullcontext():
        tree = next((t for t in inventory() if t["path"] == root), None)
        if not tree:
            raise Unsafe("unknown worktree")
        admin = admin_dir(tree, common)
        file = admin / RECORD
        records = read_records(root, file)
        if args.command == "list":
            return dict(entries=list(map(public, records)))
        if args.command in ("register", "finish"):
            row = (register if args.command == "register" else finish)(args, root, records)
            save(root, file, records)
            return public(row)
        if args.command == "guard":
            free = shutil.disk_usage(root).free
            minimum = args.min_free_gib * 1024**3
            args.task = args.run = None
            args.apply = False
            return dict(volume=root.anchor, free_bytes=free, minimum_bytes=minimum,
                        low_space=free < minimum, **reclaim(args, root, admin, records, file))
        return reclaim(args, root, admin, records, file)


if __name__ == "__main__":
    try:
        result = main(parse_args())
        print(json.dumps(result, default=str, ensure_ascii=False, indent=2))
        if result.get("low_space"):
            print("Low disk space. Review candidates before reclaiming.", file=sys.stderr)
            sys.exit(2)
        sys.exit(int(result.get("errors", False)))
    except (Unsafe, OSError, ValueError, RuntimeError, KeyError, TypeError, AttributeError) as exc:
        sys.exit(f"temp_artifacts: {exc}")
