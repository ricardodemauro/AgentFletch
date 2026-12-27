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


def prepare(work, commit=BASE, fixture=ROOT):
    source = work / "candidate"
    subprocess.run(["git", "clone", "--no-hardlinks", "--no-checkout", str(ROOT), str(source)], check=True)
    subprocess.run(["git", "checkout", "--detach", commit], cwd=source, check=True)
    packages.dotnet(source, "restore", "AgentFletch.slnx", "-warnaserror", "-p:NuGetAuditMode=all")
    packages.pack(work, source, commit, frozen=commit == BASE)
    return stage(work, fixture)


def stage(work, fixture=ROOT):
    project = work / "samples/Terminal"
    for path in [fixture / "samples/Terminal/Terminal.csproj", *(fixture / "samples/Terminal").glob("*.cs"),
                 fixture / "tests/AgentFletch.ChatFixture/ChatServer.cs",
                 fixture / "tests/AgentFletch.ChatFixture/Completion.cs",
                 fixture / "tests/AgentFletch.ChatFixtureTests/Loopback.cs",
                 fixture / "samples/AgentFletch.Stdio/StdioHost.cs",
                 fixture / "samples/AgentFletch.WebSockets/LoopbackHost.cs",
                 fixture / "samples/AgentFletch.WebSockets/SocketTransport.cs"]:
        target = work / path.relative_to(fixture)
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
    output = project / "bin/Release/net10.0"
    if fixture != ROOT:
        # Both feeds use the same package versions. Check the deployed binaries too.
        for name in packages.PACKAGES:
            entry = assets["libraries"][f"{name}/{packages.VERSION}"]
            binary = work / "cache" / entry["path"] / "lib/net10.0" / f"{name}.dll"
            packages.check(binary.read_bytes() == (output / binary.name).read_bytes(), f"Wrong {name} binary")
    return output / "Terminal.dll"


if __name__ == "__main__":
    if sys.argv[1:] == ["--test"]:
        from terminal_test import verify
        with tempfile.TemporaryDirectory() as temp:
            verify(prepare(Path(temp)), Path(temp), f"{packages.VERSION}+{BASE}")
    elif sys.argv[1:] == ["--compare-current"]:
        from terminal_test import compare
        head = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ROOT, text=True).strip()
        packages.check(head != BASE, "Select a current commit distinct from the frozen reference")
        with tempfile.TemporaryDirectory() as temp:
            current, frozen = Path(temp) / "current", Path(temp) / "frozen"
            # Use one committed snapshot of the client and hosts for both package sets.
            fixture = current / "candidate"
            candidate = prepare(current, head, fixture)
            reference = prepare(frozen, BASE, fixture)
            compare([("frozen", reference, frozen, f"{packages.VERSION}+{BASE}"),
                     ("current", candidate, current, f"{packages.VERSION}+{head}")])
    elif len(sys.argv) == 1:
        dll = prepare(Path(tempfile.mkdtemp()))
        print(f'Run: dotnet "{dll}"')
    else:
        sys.exit("Usage: python3 scripts/terminal.py [--test | --compare-current]")
