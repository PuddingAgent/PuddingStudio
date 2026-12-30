"""Prepare a frontend worktree without rewriting an unchanged dependency tree."""
import hashlib
from pathlib import Path
import shutil
import subprocess


def ensure(root: Path) -> bool:
    admin = root / "Source" / "PuddingPlatformAdmin"
    stamp = root / ".pudding-cache" / "pnpm-lock.sha256"
    modules = admin / "node_modules" / ".modules.yaml"
    digest = hashlib.sha256((admin / "pnpm-lock.yaml").read_bytes()).hexdigest()
    if modules.is_file() and stamp.is_file() and stamp.read_bytes() == digest.encode():
        return False
    stamp.parent.mkdir(exist_ok=True)
    lock = stamp.with_suffix(".installing")
    try:
        lock.mkdir()
    except FileExistsError:
        raise RuntimeError("此工作树正在准备前端依赖。请等待完成后重试，若安装已中断，请检查 " + str(lock))
    try:
        if modules.is_file() and stamp.is_file() and stamp.read_bytes() == digest.encode():
            return False
        install(admin, stamp, digest, modules)
        return True
    finally:
        lock.rmdir()


def install(admin, stamp, digest, modules):
    pnpm = shutil.which("pnpm")
    if not pnpm:
        raise RuntimeError("请先安装 pnpm，再重试准备前端。")
    store = Path(subprocess.check_output([pnpm, "store", "path"], cwd=admin, text=True).strip())
    if not store.is_absolute() or store.resolve().drive.lower() != admin.resolve().drive.lower():
        raise RuntimeError("请将 pnpm 仓库与工作树放在同一磁盘后重试。")
    stamp.unlink(missing_ok=True)
    subprocess.run([pnpm, "install", "--frozen-lockfile", "--prefer-offline"], cwd=admin, check=True)
    if not modules.is_file():
        raise RuntimeError("安装未完成，请重新运行准备命令。")
    stamp.write_bytes(digest.encode())


if __name__ == "__main__":
    print("Installed" if ensure(Path(__file__).resolve().parents[2]) else "Cache hit")
