"""Build the external delegation console from local packages."""
import hashlib
import importlib
import json
from pathlib import Path
import subprocess
import sys
import tempfile

packages = importlib.import_module("verify-packages")


def prepare(work):
    sources = ["samples/Delegation/" + name + ".cs" for name in ("Program", "Scenario", "Inspection", "PhaseA", "PhaseB", "PhaseC1", "PhaseC2", "PhaseC3", "PhaseD", "PhaseWire", "PhaseStream", "OllamaPhase")]
    sources += ["samples/SkillCreator/Authoring.cs", "samples/Delegation/CreatorAcceptance.cs"]
    sources += ["tests/AgentFletch.ChatFixture/ChatServer.cs", "tests/AgentFletch.ChatFixture/Completion.cs",
                "tests/AgentFletch.ChatFixtureTests/Loopback.cs"]
    sources.append("tests/PackageConsumer/PhaseFixture.cs")
    sources.append("tests/PackageConsumer/OllamaContract.cs")
    refs = [packages.CORE, packages.SQL, packages.FS, "AgentFletch.Workers", "Microsoft.Extensions.AI.OpenAI", "OpenAI"]
    project = packages.consumer(work, "Delegation", refs, sources)
    items = json.loads(subprocess.check_output([
        "dotnet", "msbuild", "-getItem:Compile,ProjectReference,Reference,PackageReference",
        "-property:Configuration=Release"], cwd=project))["Items"]
    packages.check(not items["ProjectReference"] and not items["Reference"], "Unexpected direct reference")
    packages.check({Path(i["FullPath"]) for i in items["Compile"]} ==
                   {project / Path(s).name for s in sources}, "Unexpected CLI source")
    for src in sources:
        packages.check((project / Path(src).name).read_bytes() == (packages.ROOT / src).read_bytes(), src)
    expected = {name: "[" + (packages.VERSION if name in packages.CURRENT_PACKAGES else packages.PINS[name]) + "]"
                for name in refs}
    packages.check({i["Identity"]: i["Version"] for i in items["PackageReference"]} == expected, "CLI pins")
    dll = project / "bin/Release/net10.0/Delegation.dll"
    print(dll.name, hashlib.sha256(dll.read_bytes()).hexdigest(), flush=True)
    return dll


def verify_cli(dll, fixture=None):
    subprocess.run(["dotnet", str(dll), "--phase-a-test"], check=True, timeout=90)
    subprocess.run(["dotnet", str(dll), "--phase-c1-test"], check=True, timeout=90)
    subprocess.run(["dotnet", str(dll), "--phase-c2-test"], check=True, timeout=90)
    subprocess.run(["dotnet", str(dll), "--phase-c3-test"], check=True, timeout=90)
    subprocess.run(["dotnet", str(dll), "--phase-d-test"], check=True, timeout=90)
    from delegation_test import verify
    verify(dll, fixture)


if __name__ == "__main__":
    if sys.argv[1:] == ["--test"]:
        with tempfile.TemporaryDirectory() as temp:
            work = Path(temp)
            packages.pack(work, packages.ROOT)
            verify_cli(prepare(work))
    elif sys.argv[1:] == ["--phase-b"]:
        from terminal import stage
        work = Path(tempfile.mkdtemp())
        packages.pack(work, packages.ROOT)
        driver = prepare(work)
        terminal = stage(work)
        print("Terminal.dll", hashlib.sha256(terminal.read_bytes()).hexdigest())
        print(f'Offline: dotnet "{driver}" --phase-b-test "{terminal}"')
    elif len(sys.argv) == 1:
        work = Path(tempfile.mkdtemp())
        packages.pack(work, packages.ROOT)
        print(f'Run: dotnet "{prepare(work)}"')
        print(f"Private build and session data: {work}")
    else:
        sys.exit("Usage: python3 scripts/delegation.py [--test | --phase-b]")
