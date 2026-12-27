"""Prepare an isolated consumer of the frozen v1 candidate."""
import importlib
import json
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

packages = importlib.import_module("verify-packages")
ROOT = packages.ROOT
BASE = "1816372b7eb21443a1fbc7066e0dcaef5dff1cf4"


def prepare(work):
    source = work / "candidate"
    subprocess.run(["git", "clone", "--no-hardlinks", "--no-checkout", str(ROOT), str(source)], check=True)
    subprocess.run(["git", "checkout", "--detach", BASE], cwd=source, check=True)
    packages.dotnet(source, "restore", "AgentFletch.slnx", "-warnaserror", "-p:NuGetAuditMode=all")
    packages.pack(work, source, BASE, frozen=True)
    project = work / "samples/Terminal"
    for path in [ROOT / "samples/Terminal/Terminal.csproj", *(ROOT / "samples/Terminal").glob("*.cs"),
                 ROOT / "tests/AgentFletch.ChatFixture/ChatServer.cs",
                 ROOT / "tests/AgentFletch.ChatFixture/Completion.cs",
                 ROOT / "tests/AgentFletch.ChatFixtureTests/Loopback.cs",
                 ROOT / "samples/AgentFletch.Stdio/StdioHost.cs",
                 ROOT / "samples/AgentFletch.WebSockets/LoopbackHost.cs",
                 ROOT / "samples/AgentFletch.WebSockets/SocketTransport.cs"]:
        target = work / path.relative_to(ROOT)
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy(path, target)
    packages.build(work, project, "Terminal", list(packages.PACKAGES))
    assets = json.loads((project / "obj/project.assets.json").read_text())
    deps = assets["project"]["frameworks"]["net10.0"]["dependencies"]
    expected = dict.fromkeys(packages.PACKAGES, packages.VERSION)
    for name in ("Microsoft.Extensions.AI.OpenAI", "OpenAI"):
        expected[name] = packages.PINS[name]
    packages.check({k: v["version"] for k, v in deps.items()} ==
                   {k: f"[{v}, {v}]" for k, v in expected.items()}, deps)
    return project / "bin/Release/net10.0/Terminal.dll"


if __name__ == "__main__":
    if sys.argv[1:] == ["--test"]:
        from terminal_test import verify
        with tempfile.TemporaryDirectory() as temp:
            verify(prepare(Path(temp)), Path(temp))
    elif len(sys.argv) == 1:
        dll = prepare(Path(tempfile.mkdtemp()))
        print(f'Run: dotnet "{dll}"')
    else:
        sys.exit("Usage: python3 scripts/terminal.py [--test]")
