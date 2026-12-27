"""End-to-end tests. All mutations are confined to disposable, independent repositories."""
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

CLI = Path(__file__).resolve().parents[1] / "Tools/Dev/worktree.py"
OWNER = ("--agent", "worker", "--task", "T1")


class Lifecycle(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory(prefix="worktree-test-")
        self.addCleanup(temp.cleanup)
        self.base = Path(temp.name).resolve()
        self.repo = self.base / "main"
        self.tree = self.base / "功能 worktree"
        self.repo.mkdir()
        self.env = {key: value for key, value in os.environ.items() if not key.startswith("GIT_")}
        self.env.update(GIT_CONFIG_NOSYSTEM="1", GIT_CONFIG_GLOBAL=os.devnull,
                        GIT_AUTHOR_NAME="Test", GIT_AUTHOR_EMAIL="test@example.invalid",
                        GIT_COMMITTER_NAME="Test", GIT_COMMITTER_EMAIL="test@example.invalid")
        self.git("init", "-b", "master")
        (self.repo / "file").write_text("base")
        (self.repo / ".gitignore").write_text("bin/\nobj/\nnode_modules/\n.local/\n")
        self.git("add", "file", ".gitignore")
        self.git("commit", "-m", "base")

    def git(self, *args):
        return subprocess.check_output(["git", *args], cwd=self.repo, env=self.env,
                                       stderr=subprocess.PIPE, encoding="utf-8").strip()

    def cli(self, *args, cwd=None, fails=False):
        result = subprocess.run([sys.executable, "-I", "-B", "-X", "utf8", CLI, *args, "--json"],
                                cwd=cwd or self.repo, env=self.env, capture_output=True, encoding="utf-8")
        if fails:
            self.assertNotEqual(result.returncode, 0, result.stdout)
            return result.stderr
        self.assertEqual(result.returncode, 0, result.stderr)
        return json.loads(result.stdout)

    def create(self):
        return self.cli("ensure", *OWNER, "--branch", "feature/one", "--path", self.tree,
                        "--purpose", "test")[0]

    def finish(self, *args):
        self.cli("finish", *OWNER, "--path", self.tree, *args)

    def reclaim(self, *args, cwd=None):
        return self.cli("reclaim", "--apply", "--path", self.tree, *args, cwd=cwd)[0]

    def test_reuse_by_task_or_branch_and_reject_conflicts(self):
        self.assertEqual(self.create()["action"], "created")
        self.assertEqual(self.create()["action"], "reused")
        self.assertEqual(self.cli("ensure", *OWNER)[0]["path"], str(self.tree))
        self.cli("ensure", *OWNER, "--branch", "other", fails=True)
        self.cli("ensure", "--agent", "other", "--task", "T2", "--branch", "feature/one", fails=True)
        self.cli("finish", "--agent", "other", "--task", "T1", "--path", self.tree, fails=True)
        self.assertEqual(len(self.cli("list")), 2)
        self.assertIn("active", self.reclaim()["reasons"])

    def test_explicit_release_dry_run_cooldown_apply_and_no_branch_deletion(self):
        self.create()
        self.finish()
        self.cli("reclaim", fails=True)
        self.cli("reclaim", "--dry-run", "--apply", fails=True)
        self.assertIn("cooldown", self.reclaim("--idle-days", "1")["reasons"])
        candidate = self.cli("reclaim", "--dry-run", "--path", self.tree)[0]
        self.assertEqual(candidate["category"], "reclaimable")
        expected = sum(p.stat().st_size for p in self.tree.iterdir() if p.is_file())
        self.assertGreater(expected, 0)
        self.assertEqual(candidate["estimated_bytes"], expected)
        self.assertTrue(self.tree.exists())
        self.assertEqual(self.reclaim()["category"], "removed")
        self.assertFalse(self.tree.exists())
        self.assertEqual(self.git("rev-parse", "feature/one"), self.git("rev-parse", "master"))
        self.assertEqual(len(self.cli("reclaim", "--apply")), 1)
        self.assertEqual(self.create()["action"], "created")

    def test_unmerged_needs_acceptance_bound_to_head(self):
        self.create()
        self.git("-C", self.tree, "commit", "--allow-empty", "-m", "unmerged")
        self.finish()
        self.assertIn("not-merged", self.reclaim()["reasons"])
        self.finish("--accepted")
        self.git("-C", self.tree, "commit", "--allow-empty", "-m", "later")
        self.assertIn("changed-since-finish", self.reclaim()["reasons"])
        self.finish("--accepted")
        self.assertEqual(self.reclaim()["category"], "removed")
        self.assertTrue(self.git("rev-parse", "feature/one"))

    def test_dirty_staged_and_untracked_always_win(self):
        self.create()
        self.finish("--accepted")
        tracked = self.tree / "file"
        tracked.write_text("changed")
        self.assertEqual(self.reclaim()["category"], "dirty")
        self.git("-C", self.tree, "add", "file")
        self.assertEqual(self.reclaim()["category"], "dirty")
        self.git("-C", self.tree, "commit", "-m", "staged")
        self.finish("--accepted")
        (self.tree / "new").mkdir()
        (self.tree / "new/note").write_text("local work")
        self.assertEqual(self.reclaim("--include-build-outputs")["category"], "dirty")
        self.assertEqual((self.tree / "new/note").read_text(), "local work")

    def test_ignored_data_is_protected_and_build_outputs_require_opt_in(self):
        self.create()
        self.finish()
        (self.tree / "bin").mkdir()
        (self.tree / "bin/sample").write_text("test")
        self.assertIn("ignored-files", self.reclaim()["reasons"])
        (self.tree / ".local").mkdir()
        (self.tree / ".local/note").write_text("keep")
        self.assertIn("ignored-files", self.reclaim("--include-build-outputs")["reasons"])
        self.assertTrue((self.tree / ".local/note").exists())

    def test_cache_only(self):
        self.create()
        self.finish()
        (self.tree / "node_modules").mkdir()
        (self.tree / "node_modules/cache").write_text("build")
        self.assertEqual(self.reclaim("--include-build-outputs")["category"], "removed")

    def test_build_output_opt_in_does_not_discard_an_independent_repository(self):
        self.create()
        self.finish("--accepted")
        nested = self.tree / "bin" / "other project"
        self.git("init", "-b", "master", nested)
        note = nested / "work"
        note.write_text("uncommitted")
        preview = self.cli("reclaim", "--dry-run", "--include-build-outputs", "--path", self.tree)[0]
        self.assertIn("nested-repository", preview["reasons"])
        self.assertIn("nested-repository", self.reclaim("--include-build-outputs")["reasons"])
        self.assertEqual(note.read_text(), "uncommitted")

    def test_registration_cannot_give_the_same_task_two_directories(self):
        self.create()
        other = self.base / "other"
        self.git("worktree", "add", "-b", "another", other)
        self.cli("register", *OWNER, "--path", other, "--purpose", "duplicate", fails=True)
        self.assertEqual(self.cli("ensure", *OWNER)[0]["path"], str(self.tree))
        self.assertIn("unknown-owner", self.cli("list", "--path", other)[0]["reasons"])

    def test_main_current_locked_and_reactivated(self):
        self.create()
        self.finish()
        self.assertIn("current", self.reclaim(cwd=self.tree)["reasons"])
        self.git("worktree", "lock", self.tree)
        rows = self.cli("reclaim", "--apply")
        self.assertIn("main", rows[0]["reasons"])
        self.assertIn("locked", rows[1]["reasons"])
        self.git("worktree", "unlock", self.tree)
        self.assertEqual(self.create()["state"], "active")
        self.assertIn("active", self.reclaim()["reasons"])

    def test_unregistered_merged_requires_explicit_adoption(self):
        self.git("worktree", "add", "-b", "feature/one", self.tree)
        self.assertIn("unknown-owner", self.reclaim()["reasons"])
        self.cli("ensure", *OWNER, "--branch", "feature/one", fails=True)
        self.cli("register", *OWNER, "--path", self.tree, "--purpose", "adopt")
        self.assertEqual(self.create()["action"], "reused")
        self.finish()
        self.assertEqual(self.reclaim()["category"], "removed")

    def test_hidden_index_files_and_git_operation(self):
        self.create()
        self.finish()
        self.git("-C", self.tree, "update-index", "--assume-unchanged", "file")
        (self.tree / "file").write_text("hidden work")
        self.assertIn("hidden-index-entries", self.reclaim()["reasons"])
        admin = Path(self.git("-C", self.tree, "rev-parse", "--absolute-git-dir"))
        (admin / "index.lock").touch()
        self.assertIn("git-operation", self.reclaim()["reasons"])

    def test_nested_and_detached(self):
        self.create()
        self.finish("--accepted")
        child = self.tree / "bin/nested"
        self.git("worktree", "add", "--detach", child)
        self.assertIn("contains-worktree", self.reclaim("--include-build-outputs")["reasons"])
        self.assertIn("detached", self.cli("list", "--path", child)[0]["reasons"])
        self.assertTrue((child / ".git").is_file())

    def test_orphan_and_corrupt_registration_do_not_remove(self):
        self.create()
        self.finish()
        admin = Path(self.git("-C", self.tree, "rev-parse", "--absolute-git-dir"))
        (admin / "pudding-lifecycle.json").write_text("{")
        self.cli("reclaim", "--apply", fails=True)
        self.assertTrue(self.tree.exists())
        moved = self.base / "moved"
        self.tree.rename(moved)
        self.cli("reclaim", "--apply", fails=True)
        self.assertTrue((moved / "file").exists())
        self.assertIn("feature/one", self.git("worktree", "list"))

    def test_hardlinks_are_not_counted_as_released_space(self):
        self.create()
        self.finish()
        os.link(self.tree / "file", self.base / "shared")
        row = self.cli("reclaim", "--dry-run", "--path", self.tree)[0]
        expected = (self.tree / ".git").stat().st_size + (self.tree / ".gitignore").stat().st_size
        self.assertEqual(row["estimated_bytes"], expected)

    def test_no_master_or_wrong_branch_cannot_be_reclaimed(self):
        self.create()
        self.finish()
        self.git("branch", "-m", "master", "other")
        self.assertIn("no-master", self.reclaim()["reasons"])
        self.git("-C", self.tree, "switch", "-c", "different")
        self.cli("reclaim", "--apply", fails=True)
        self.assertTrue(self.tree.exists())

    def test_reject_nested_creation_and_concurrent_writers(self):
        self.cli("ensure", *OWNER, "--branch", "bad", "--path", self.repo / "bin/bad",
                 "--purpose", "bad", fails=True)
        (self.repo / ".git/pudding-lifecycle.lock").touch()
        self.cli("ensure", *OWNER, "--branch", "bad", "--path", self.tree,
                 "--purpose", "bad", fails=True)
        self.assertFalse(self.tree.exists())


if __name__ == "__main__":
    unittest.main(verbosity=2)
