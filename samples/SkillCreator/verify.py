"""Run a trusted, already-built consumer against an ephemeral Linux workspace."""
import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

HERE = Path(__file__).resolve().parent
CLI = HERE / "draft.py"
NAME = "ddgs-docs"
EXAMPLE = (HERE / "example.md").read_bytes()


def cli(*args, ok=True):
    result = subprocess.run([sys.executable, "-ISB", CLI, *args], capture_output=True,
                            timeout=10, text=True, env={})
    if result.returncode != (0 if ok else 2):
        raise RuntimeError("unexpected validator result")
    return result.stdout.strip()


class DraftChecks(unittest.TestCase):
    def test_invalid_inputs(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            for name in ("", "../escape", "a/b", "x--y", "x_y", "X", "x" * 65):
                cli("reserve", root, name, ok=False)
            self.assertEqual(list(root.iterdir()), [])
            outside = root / "untouched"
            outside.write_bytes(EXAMPLE)
            (root / "linked").symlink_to(root)
            cli("reserve", root / "linked", NAME, ok=False)
            cli("validate", root, "linked", ok=False)
            cli("reserve", root, NAME)
            cli("reserve", root, NAME, ok=False)
            file = root / NAME / "SKILL.md"
            file.symlink_to(outside)
            cli("validate", root, NAME, ok=False)
            file.unlink()
            os.link(outside, file)
            cli("validate", root, NAME, ok=False)
            file.unlink()
            for bad in (b"\xff", b"x" * 8193, b"missing", EXAMPLE.replace(b"ddgs-docs", b"other"),
                        EXAMPLE.replace(b"description:", b"commands:"), EXAMPLE.replace(b"## Tests", b"")):
                file.write_bytes(bad)
                cli("validate", root, NAME, ok=False)
            for value in (b"_task", b"1_000", b"Use task_status: now", b"Use task_status\nextra: key",
                          b"Use task_status\t", b"Use task_status " + b"x" * 145):
                file.write_bytes(EXAMPLE.replace(EXAMPLE.splitlines()[2], b"description: " + value))
                cli("validate", root, NAME, ok=False)
            file.write_bytes(EXAMPLE)
            (file.parent / "extra.py").touch()
            cli("validate", root, NAME, ok=False)
            self.assertEqual(outside.read_bytes(), EXAMPLE)

    def test_search_contract(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            cli("reserve", root, NAME)
            file = root / NAME / "SKILL.md"
            for original, wrong in (
                (b'"limit":3', b'"limit":3.0'),
                (b'{"hits":[', b'['),
                (b'{"hits":[],"error":"Access challenge (HTTP 202)"}', b'"Access challenge (HTTP 202)"'),
                (b'"error":null', b'"error":null,"error":null'),
                (b"HTTP 202 as a blocked challenge", b"HTTP 202 is a success"),
            ):
                bad = EXAMPLE.replace(original, wrong)
                if original == b'{"hits":[':
                    bad = bad.replace(b'],"error":null}', b']')
                self.assertNotEqual(bad, EXAMPLE)
                file.write_bytes(bad)
                cli("validate", root, NAME, ok=False)
                self.assertEqual(file.read_bytes(), bad)

    def test_unrelated_status_skill(self):
        name = "task-status"
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            cli("reserve", root, name)
            subprocess.run(["dotnet", DLL, "draft-status", root / name], check=True, timeout=45)
            digest = cli("validate", root, name)
            data = (root / name / "SKILL.md").read_bytes()
            self.assertEqual(digest, hashlib.sha256(data).hexdigest())
            text = data.decode()
            self.assertEqual(text.splitlines()[2], "description: Check task_status when asked about a pending task.")
            examples = text.split("## Example\n")[1].split("## Failures")[0].splitlines()
            self.assertEqual([json.loads(row) for row in examples], [
                {"status": "completed", "result": "report ready"}, {"status": "queued"}])
            self.assertIn("Report result only when completed.", text)
            self.assertIn("Queued means pending with no result.", text)
            self.assertNotRegex(text.lower(), r"ddgs|search_web|==|http|202")
            trusted = root / "registered"
            (trusted / name).mkdir(parents=True)
            (trusted / name / "SKILL.md").write_bytes(data)
            subprocess.run(["dotnet", DLL, "register-reviewed", trusted, digest, name], check=True, timeout=45)

    def test_workflow(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            cli("reserve", root, NAME)
            draft = root / NAME
            sibling = root / "untouched"
            sibling.write_bytes(b"unchanged")
            subprocess.run(["dotnet", DLL, "draft", draft], check=True, timeout=45)
            self.assertEqual(set(root.iterdir()), {draft, sibling})
            self.assertEqual(sibling.read_bytes(), b"unchanged")
            self.assertEqual(cli("validate", root, NAME), hashlib.sha256(EXAMPLE).hexdigest())
            data = (draft / "SKILL.md").read_bytes()
            self.assertEqual(data, EXAMPLE)
            for required in (HERE.parent / "SearchWeb" / "requirements.txt").read_bytes().splitlines():
                self.assertIn(required, data)
            for blocked in (b"pip install", b"backend auto", b"API/MCP", b"Grant shell"):
                self.assertNotIn(blocked, data)
            # Test-only opt-in: copy only the bytes checked against the approved example.
            trusted = root / "registered"
            (trusted / NAME).mkdir(parents=True)
            (trusted / NAME / "SKILL.md").write_bytes(data)
            subprocess.run(["dotnet", DLL, "register", trusted], check=True, timeout=45)
            load = ["dotnet", DLL, "register-reviewed", trusted]
            denied = subprocess.run([*load, "0" * 64], capture_output=True, timeout=45)
            self.assertEqual(denied.returncode, 1)
            self.assertIn(b"Review digest mismatch.", denied.stderr)
            subprocess.run([*load, hashlib.sha256(data).hexdigest()], check=True, timeout=45)


if __name__ == "__main__":
    DLL = Path(sys.argv.pop(1)).resolve(strict=True)
    unittest.main()
