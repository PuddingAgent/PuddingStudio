"""End-to-end checks in disposable Git repositories only."""
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

CLI = Path(__file__).resolve().parents[1] / "Tools/Dev/temp_artifacts.py"
KEY = ("--agent", "builder", "--task", "T450", "--run", "build1")


class Artifacts(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory(prefix="pudding-artifacts-")
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve()
        self.path = self.root / ".work/T450/build1"
        self.env = {k: v for k, v in os.environ.items() if not k.startswith("GIT_")}
        self.env.update(GIT_CONFIG_NOSYSTEM="1", GIT_CONFIG_GLOBAL=os.devnull,
                        GIT_AUTHOR_NAME="Test", GIT_AUTHOR_EMAIL="test@example.invalid",
                        GIT_COMMITTER_NAME="Test", GIT_COMMITTER_EMAIL="test@example.invalid")
        self.git("init", "-b", "master")
        (self.root / ".gitignore").write_text(".work/\ntemp/\nbin/\n")
        self.git("add", ".gitignore")
        self.git("commit", "-m", "initial")

    def git(self, *args):
        subprocess.run(["git", *args], cwd=self.root, env=self.env, capture_output=True, check=True)

    def cli(self, *args, code=0):
        result = subprocess.run([sys.executable, "-B", "-X", "utf8", CLI, *args],
                                cwd=self.root, env=self.env, capture_output=True, encoding="utf-8")
        self.assertEqual(result.returncode, code, (args, result.stdout, result.stderr))
        return json.loads(result.stdout) if result.stdout else result.stderr

    def start(self, ttl=0):
        self.cli("register", *KEY, "--purpose", "test", "--deletable", "--ttl-hours", str(ttl))
        (self.path / "obj").mkdir()
        (self.path / "obj/a.dll").write_bytes(b"abcd")
        (self.path / "a.tmp").write_bytes(b"xyz")

    def skipped(self, reason):
        result = self.cli("reclaim", "--apply")
        self.assertEqual(result["total_bytes"], 0)
        self.assertIn(reason, result["results"][0]["reason"])
        self.assertTrue((self.path / "obj/a.dll").exists())

    @unittest.skipUnless(os.name == "nt", "Windows exclusive handles")
    def test_expired(self):
        self.start()
        self.cli("finish", *KEY)
        row = self.cli("list")["entries"][0]
        self.assertEqual((row["state"], row["bytes"]), ("released", 7))
        for mode in ([], ["--dry-run"]):
            plan = self.cli("reclaim", *mode)
            self.assertEqual(plan["results"][0]["status"], "candidate", plan)
            self.assertEqual(plan["total_bytes"], 7)
            self.assertTrue(self.path.exists())
        result = self.cli("reclaim", "--apply")
        self.assertEqual(result["total_bytes"], 7, result)
        self.assertFalse(self.path.exists())
        self.assertEqual(self.cli("list")["entries"], [])

    @unittest.skipUnless(os.name == "nt", "Windows exclusive handles")
    def test_accepted_and_locked(self):
        self.start(72)
        self.cli("finish", *KEY, "--accepted")
        with (self.path / "obj/a.dll").open("rb"):
            self.skipped("locked")
        self.assertTrue((self.path / "a.tmp").exists())
        self.assertEqual(self.cli("reclaim", "--apply")["total_bytes"], 7)

    def test_owner_active_and_expiry(self):
        self.start()
        self.cli("finish", *KEY, "--agent", "other", code=1)
        self.skipped("active")

    def test_ttl_not_elapsed(self):
        self.start(72)
        self.cli("finish", *KEY)
        self.skipped("unexpired")

    def test_protected(self):
        self.start()
        for name in ["data.db", "state.sqlite-wal", "app.log", "app.log.2.tmp",
                     "user.txt", ".git", "secrets.cache", "x.db-shm.bin"]:
            with self.subTest(name=name):
                protected = self.path / name
                protected.touch()
                self.cli("finish", *KEY, "--accepted", code=1)
                self.assertTrue(protected.exists())
                protected.unlink()
        self.skipped("active")

    def test_dirty_and_tracked(self):
        self.start()
        self.cli("finish", *KEY)
        (self.root / "untracked").touch()
        self.skipped("dirty")
        (self.root / "untracked").unlink()
        self.git("add", "-f", ".work/T450/build1/a.tmp")
        self.skipped("dirty")
        self.git("commit", "-m", "tracked")
        self.skipped("tracked")

    def test_changed_and_hardlink(self):
        self.start()
        self.cli("finish", *KEY)
        (self.path / "a.tmp").write_bytes(b"more data")
        self.skipped("changed")
        os.link(self.path / "a.tmp", self.path / "link.tmp")
        self.skipped("hardlink")

    def test_unknown_and_legacy(self):
        old = self.root / "temp/build/guardian"
        old.mkdir(parents=True)
        (old / "app.dll").write_bytes(b"123")
        self.path.mkdir(parents=True)
        self.cli("register", *KEY, "--purpose", "existing", code=1)
        self.cli("register", *KEY, "--run", "../escape", "--purpose", "unsafe", code=2)
        self.assertEqual(self.cli("reclaim", "--apply")["results"], [])
        self.assertEqual(self.cli("scan", "--top", "1")["directories"][0]["bytes"], 3)
        self.assertTrue(old.exists())

    def test_guard_retention(self):
        self.cli("register", *KEY, "--purpose", "keep")
        self.cli("finish", *KEY, "--accepted")
        guard = self.cli("guard", "--min-free-gib", "100000000", code=2)
        self.assertTrue(guard["low_space"])
        self.assertEqual(guard["results"][0]["reason"], "retained")
        self.assertTrue(self.path.exists())

    def test_empty_filters_cannot_expand_scope(self):
        self.start()
        self.cli("finish", *KEY)
        self.cli("reclaim", "--apply", "--task", "", code=2)
        self.cli("reclaim", "--apply", "--task", "T450", "--run", "", code=2)
        self.assertTrue(self.path.exists())

    def test_nested_repository_above_run(self):
        self.start()
        self.cli("finish", *KEY)
        (self.path.parent / ".git").mkdir()
        self.skipped("nested-repository")

    def test_readonly_output(self):
        self.start()
        self.cli("finish", *KEY)
        protected = self.path / "obj/a.dll"
        protected.chmod(0o444)
        try:
            self.skipped("read-only-output")
            self.assertTrue((self.path / "a.tmp").exists())
        finally:
            protected.chmod(0o644)

    def test_no_implicit_apply(self):
        self.start()
        self.cli("finish", *KEY)
        self.cli("reclaim", "--app", code=2)
        self.cli("reclaim", "--apply", "--dry-run", code=2)
        self.assertTrue(self.path.exists())

    @unittest.skipUnless(os.name == "nt", "Windows directory junction")
    def test_junction(self):
        self.start()
        self.cli("finish", *KEY)
        out = self.root / ".work/outside"
        out.mkdir()
        (out / "a.tmp").write_bytes(b"outside")
        link = self.path / "redirect"
        subprocess.run(["cmd", "/c", "mklink", "/J", str(link), str(out)],
                       check=True, capture_output=True)
        self.skipped("link")
        self.assertEqual((out / "a.tmp").read_bytes(), b"outside")

    def test_tampered_registry(self):
        self.start()
        self.cli("finish", *KEY)
        file = self.root / ".git/pudding-temp-artifacts.json"
        data = json.loads(file.read_text(encoding="utf-8"))
        data["entries"][0]["path"] = str(self.root)
        file.write_text(json.dumps(data), encoding="utf-8")
        self.assertIn("invalid registration", self.cli("reclaim", "--apply", code=1))
        self.assertTrue(self.path.exists())


if __name__ == "__main__":
    unittest.main()
