"""Read-only size survey. Never use discovery to grant deletion rights."""
import os
from pathlib import Path
import stat

from worktree import Unsafe, admin_dir, git, inventory


def redirected(info):
    return stat.S_ISLNK(info.st_mode) or bool(
        getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT)


def survey():
    common = Path(git("rev-parse", "--path-format=absolute", "--git-common-dir")).resolve(strict=True)
    trees = inventory()
    roots = {tree["path"] for tree in trees}
    rows, issues = [], []

    def entries(parent):
        try:
            with os.scandir(parent) as items:
                for entry in items:
                    path = Path(entry.path)
                    if entry.name.casefold() == ".git" or path in roots:
                        continue
                    try:
                        info = entry.stat(follow_symlinks=False)
                        if not redirected(info):
                            yield path, info
                    except OSError:
                        issues.append(path)
        except OSError:
            issues.append(parent)

    def measure(path):
        pending, size = [path], 0
        while pending:
            for child, info in entries(pending.pop()):
                if stat.S_ISDIR(info.st_mode):
                    pending.append(child)
                elif stat.S_ISREG(info.st_mode):
                    size += info.st_size
        return size

    def discover(root):
        # Split legacy builds and .work by immediate child. Never descend into
        # a second registered worktree, a link or the Git administrative area.
        pending = [root]
        while pending:
            parent = pending.pop()
            for path, info in entries(parent):
                if not stat.S_ISDIR(info.st_mode):
                    continue
                name = path.name.casefold()
                if name in {"bin", "obj", "node_modules", "artifacts"}:
                    yield path
                elif parent == root and name in {".work", "temp"}:
                    for sub, meta in entries(path):
                        if not stat.S_ISDIR(meta.st_mode):
                            continue
                        if name == "temp" and sub.name.casefold() in {"build", "artifacts"}:
                            yield from (p for p, m in entries(sub) if stat.S_ISDIR(m.st_mode))
                        else:
                            yield sub
                elif parent != root or name in {"source", "tests", "samples", "tools", "testscripts"}:
                    pending.append(path)

    scanned = 0
    for tree in trees:
        root = tree["path"]
        try:
            admin_dir(tree, common)
        except (OSError, Unsafe, ValueError, RuntimeError):
            issues.append(root)
            continue
        scanned += 1
        for path in discover(root):
            before = len(issues)
            size = measure(path)
            rows.append(dict(worktree=root, path=path.relative_to(root).as_posix(),
                             bytes=size, incomplete=len(issues) != before))
    return dict(scanned=scanned, trees=len(trees), issues=issues,
                directories=sorted(rows, key=lambda row: -row["bytes"]))
