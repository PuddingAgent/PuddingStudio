"""Exercise the mixed Windows PowerShell / pwsh scan with isolated source fixtures."""
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest


SCRIPTS = Path(__file__).resolve().parent
WINDOWS_PS = shutil.which("powershell.exe")
PWSH = shutil.which("pwsh.exe")


@unittest.skipUnless(WINDOWS_PS, "requires Windows PowerShell")
class ScriptGateTests(unittest.TestCase):
    def setUp(self):
        work = SCRIPTS.parent / ".work" / "script-gate-tests"
        work.mkdir(parents=True, exist_ok=True)
        directory = tempfile.TemporaryDirectory(dir=work)
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name)
        self.core = self.root / "batch \u6d4b\u8bd5.ps1"
        self.desktop = self.root / "default.ps1"
        self.desktop.write_text("Get-Date\n", encoding="ascii")

    def check(self, script, *args, expected=0, env=None):
        result = subprocess.run(
            [WINDOWS_PS, "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script, *args],
            cwd=self.root, env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=60,
        )
        output = result.stdout.decode("ascii", errors="replace")
        self.assertEqual(expected, result.returncode, output)
        return output

    @unittest.skipUnless(PWSH, "requires pwsh")
    def test_parameter_binding_and_file_counts(self):
        gate = SCRIPTS / "check-script-runtime-compat.ps1"
        call = "Invoke-RestMethod -NoProxy -TimeoutSec 4\n"
        self.core.write_text("#Requires -Version 7.0\n" + call, encoding="ascii")
        output = self.check(gate, "-Root", self.root, "-StrictCommands")
        self.assertEqual(2, output.count("FILES=1 ANALYSED=1"))
        self.assertIn("ENGINE=5.1", output)
        self.assertIn("ENGINE=7.", output)
        self.desktop.write_text(call, encoding="ascii")
        self.assertIn("PARAM_MISSING=1", self.check(gate, "-Root", self.root, expected=1))
        self.desktop.write_text("Get-Date\n", encoding="ascii")
        self.core.write_text("#requires -Version 7.0\nGet-Date -InvalidParam\n", encoding="ascii")
        self.assertIn("PARAM_MISSING=1", self.check(gate, "-Root", self.root, expected=1))

    @unittest.skipUnless(PWSH, "requires pwsh")
    def test_core_parse_failure_and_strict_path(self):
        self.core.write_text("#requires -Version 7.0\n$x = (\n", encoding="ascii")
        for suffix, code in (("encodings", 1), ("runtime-compat", 2), ("paths", 2)):
            self.check(SCRIPTS / f"check-script-{suffix}.ps1", "-Root", self.root, expected=code)
        absent = Path(self.root.anchor) / self.root.name / "absent"
        self.core.write_text(f"#requires -Version 7.0\n$x = '{absent}'\n", encoding="utf-8")
        paths = SCRIPTS / "check-script-paths.ps1"
        self.assertIn("MISSING_PATH=1", self.check(paths, "-Root", self.root))
        self.check(paths, "-Root", self.root, "-StrictPaths", expected=1)

    def test_absent_pwsh_baseline_is_pinned_to_directory_and_version(self):
        for name in ("run-gates.ps1", "Get-ScriptGateScope.ps1", "check-script-encodings.ps1"):
            shutil.copyfile(SCRIPTS / name, self.root / name)
        args = (self.root / "run-gates.ps1", "-Skip", "C-1,SLNX,C-6,C-7")
        env = dict(os.environ, PATH=str(Path(WINDOWS_PS).parent))
        known = self.root / "test-pudding-guardian.ps1"
        known.write_text("#requires -Version 7.0\n", encoding="ascii")
        self.assertIn("BASELINE_PS7=1", self.check(*args, env=env))
        sub = self.root / "other"
        sub.mkdir()
        shutil.copyfile(known, sub / known.name)
        self.assertIn("FAIL: pwsh unavailable", self.check(*args, expected=1, env=env))
        (sub / known.name).unlink()
        known.write_text("#requires -Version 7.1\n", encoding="ascii")
        self.assertIn("requires PS 7.1", self.check(*args, expected=1, env=env))


if __name__ == "__main__":
    unittest.main()
