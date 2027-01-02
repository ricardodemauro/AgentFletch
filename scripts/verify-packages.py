"""Build and exercise disposable local candidates from an audited solution restore."""
import hashlib
import json
import shutil
import subprocess
import tempfile
import xml.etree.ElementTree as ET
import zipfile
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
VERSION = "1.0.0-local.16"
PINS = {e.get("Include"): e.get("Version") for e in
        ET.parse(ROOT / "Directory.Packages.props").iter("PackageVersion")}
CORE = "AgentFletch"
SQL = CORE + ".Storage.Sqlite"
PI = CORE + ".Protocol"
AI = "Microsoft.Extensions.AI.Abstractions"
EF = "Microsoft.EntityFrameworkCore.Sqlite"
PACKAGES = {CORE: {AI: PINS[AI]}, PI: {CORE: VERSION}, SQL: {CORE: VERSION, EF: PINS[EF]}}
FS = CORE + ".Tools.FileSystem"
CURRENT_PACKAGES = {**PACKAGES, CORE + ".Workers": {CORE: VERSION}, FS: {CORE: VERSION}}


def check(condition, detail):
    if not condition:
        raise RuntimeError(str(detail))


def dotnet(directory, *args):
    print("+ dotnet", *args, flush=True)
    subprocess.run(["dotnet", *args], cwd=directory, check=True, timeout=180)


def audit(feed, source, commit, *, frozen=False):
    expected_packages = PACKAGES if frozen else CURRENT_PACKAGES
    check(sorted(p.name for p in feed.iterdir()) ==
          sorted(f"{name}.{VERSION}.nupkg" for name in expected_packages), "Unexpected package set")
    manifests = {"README.md": "src/README.md", "LICENSE": "LICENSE"} if frozen else {
        "README.md": "src/README.md", "LICENSE": "LICENSE", "LICENSE-SCOPE.txt": "LICENSE-SCOPE.txt",
        "LICENSES/Apache-2.0.txt": "LICENSES/Apache-2.0.txt"}
    if not frozen:
        # v1.1 template with only the project copyright line substituted.
        check(hashlib.sha256((source / "LICENSE").read_text(encoding="utf-8").encode()).hexdigest() ==
              "a6cc22bb205b94bd021c0ddbad889db1c7577517018fca5ec8c58f9904708cdd", "MITNC-1.1")
    for name, expected in expected_packages.items():
        with zipfile.ZipFile(feed / f"{name}.{VERSION}.nupkg") as package:
            files = ["_rels/.rels", "[Content_Types].xml", f"{name}.nuspec", *manifests, f"lib/net10.0/{name}.dll",
                     "package/services/metadata/core-properties/nuget.psmdcp"]
            check(sorted(package.namelist()) == sorted(files), package.namelist())
            for entry in files:
                payload = package.read(entry).replace(b"\0", b"")
                check(str(source / "src").encode() not in payload, f"Local source path in {entry}")
                check(b"fixture-only" not in payload, f"Fixture credential in {entry}")
            for entry, path in manifests.items():
                manifest_path = source / path
                check(package.read(entry) == manifest_path.read_bytes(), entry)
            meta = ET.fromstring(package.read(f"{name}.nuspec")).find("{*}metadata")
            if commit:
                check(meta.find("{*}repository").get("commit") == commit, "Wrong candidate commit")
            license_node, = meta.findall("{*}license")
            check(license_node.get("type") == ("expression" if frozen else "file"), name)
            for key, value in {"id": name, "version": VERSION, "license": "Apache-2.0" if frozen else "LICENSE",
                               "readme": "README.md"}.items():
                check(meta.findtext("{*}" + key) == value, (name, key))
            group, = meta.findall(".//{*}group")
            check(group.get("targetFramework") == "net10.0", name)
            deps = sorted((d.get("id"), d.get("version")) for d in group)
            check(deps == sorted(expected.items()), deps)
            print(name, deps)


def consumer(work, name, references, sources):
    project = work / name
    dotnet(work, "new", "console", "--framework", "net10.0", "--no-restore", "-o", name)
    for src in sources:
        shutil.copy(ROOT / src, project)
    csproj = project / f"{name}.csproj"
    tree = ET.parse(csproj)
    items = ET.SubElement(tree.getroot(), "ItemGroup")
    if name in ("SkillCreator", "Delegation"):
        shutil.copy(ROOT / "samples/SkillCreator/search-contract.json", project)
        ET.SubElement(items, "EmbeddedResource", Include="search-contract.json", LogicalName="search-contract.json")
    if name == "Delegation":
        creator = ROOT / "samples/SkillCreator"
        for source, key in (("skills/skill-creator/SKILL.md", "creator.md"), ("example.md", "fixture.md")):
            shutil.copy(creator / source, project / key)
            ET.SubElement(items, "EmbeddedResource", Include=key, LogicalName=key)
    if name in ("Fixture", "Delegation"):
        ET.SubElement(items, "FrameworkReference", Include="Microsoft.AspNetCore.App")
    for package in references:
        version = VERSION if package in CURRENT_PACKAGES else PINS[package]
        ET.SubElement(items, "PackageReference", Include=package, Version=f"[{version}]")
    tree.write(csproj)
    build(work, project, name, references)
    if name == "Delegation":
        return project
    if name == "SkillCreator":
        root = ROOT / "samples/SkillCreator"
        output = project / "bin/Release/net10.0"
        shutil.copytree(root / "skills", output / "skills")
        shutil.copy(root / "example.md", output)
        subprocess.run(["python3", "-ISB", str(root / "verify.py"), str(output / "SkillCreator.dll")],
                       check=True, timeout=120)
        return
    if name in ("SearchWeb", "Retrieval"):
        shutil.copytree(ROOT / "samples/SearchWeb/skills", project / "bin/Release/net10.0/skills")
    if name == "SearchWeb":
        from search_web_test import verify_process
        dotnet(project, "run", "-c", "Release", "--no-build")
        dotnet(project, "run", "-c", "Release", "--no-build", "--", "--ollama-fixture")
        verify_process(project / "bin/Release/net10.0")
        return
    dotnet(project, "run", "-c", "Release", "--no-build", "--", str(work / (name + "-state")))


def build(work, project, name, references):
    isolated = name in ("Delegation", "FileSystem", "SkillCreator")
    cache = work / (name.lower() + "-cache" if isolated else "cache")
    if isolated:
        check(not cache.exists(), "Expected fresh cache")
    dotnet(project, "restore", "--configfile", str(work / "NuGet.Config"),
           "--packages", str(cache), "-warnaserror", "-p:NuGetAuditMode=all")
    assets = json.loads((project / "obj/project.assets.json").read_text())
    libraries = assets["libraries"]
    check(all(v["type"] == "package" for v in libraries.values()), "Project dependency")
    for package in CURRENT_PACKAGES:
        if package in references or package == CORE:
            file = f"{package}.{VERSION}.nupkg"
            cached = cache / libraries[f"{package}/{VERSION}"]["path"] / file.lower()
            check(cached.read_bytes() == (work / "feed" / file).read_bytes(), file)
    if name == "Delegation":
        check(set(assets["packageFolders"]) == {str(cache)}, "Unexpected cache")
        check({k.split("/")[0] for k in libraries if k.startswith(CORE)} ==
              {CORE, SQL, FS, CORE + ".Workers"}, "Unexpected CLI library graph")
        for name_pin in ("Microsoft.Extensions.AI.OpenAI", "OpenAI", AI, EF):
            check(f"{name_pin}/{PINS[name_pin]}" in libraries, name_pin)
    if name in ("FileSystem", "SkillCreator"):
        check(set(libraries) == {f"{FS}/{VERSION}", f"{CORE}/{VERSION}", f"{AI}/{PINS[AI]}"}, libraries.keys())
    if name in ("Standalone", "SearchWeb", "FetchPage", "Retrieval"):
        check(set(libraries) == {f"{CORE}/{VERSION}", f"{AI}/{PINS[AI]}"}, libraries.keys())
    if name == "Sqlite":
        check(f"{EF}/{PINS[EF]}" in libraries, "Missing provider")
        check(not any(key.startswith((PI, "OpenAI/", "Microsoft.Extensions.AI.OpenAI/"))
                      for key in libraries), "Unexpected adapter")
    for key, info in libraries.items():
        folder = cache / info["path"]
        license_id = ET.parse(next(folder.glob("*.nuspec"))).findtext(".//{*}license")
        notices = [f for f in info["files"] if "notice" in f.lower()]
        print(key, license_id, *notices)
        package_id = key.split("/")[0]
        if package_id in CURRENT_PACKAGES:
            # Compare to the exact local feed audited above, including the frozen reference.
            with zipfile.ZipFile(work / "feed" / f"{package_id}.{VERSION}.nupkg") as local:
                check(license_id == ET.fromstring(local.read(f"{package_id}.nuspec")).findtext(".//{*}license"), key)
        else:
            check(license_id in ("MIT", "Apache-2.0"), key)
        check(not key.startswith("Microsoft.EntityFrameworkCore.Design/"), key)
    dotnet(project, "build", "-c", "Release", "--no-restore", "-warnaserror")
    dotnet(project, "format", "--no-restore", "--verify-no-changes")


def pack(work, source, commit=None, *, frozen=False):
    feed = work / "feed"
    dotnet(source, "pack", "AgentFletch.slnx", "-c", "Release", "--no-restore", "-warnaserror",
           f"-p:Version={VERSION}", "-p:GenerateRuntimeConfigurationFiles=false", "-o", str(feed))
    sha = commit or subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=source, text=True).strip()
    audit(feed, source, sha, frozen=frozen)
    for path in sorted(feed.glob("*.nupkg")):
        print(sha, path.name, hashlib.sha256(path.read_bytes()).hexdigest())
    (work / "NuGet.Config").write_text("""<configuration>
  <packageSources>
    <clear />
    <add key="local" value="./feed" />
    <add key="nuget" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="local"><package pattern="AgentFletch*" /></packageSource>
    <packageSource key="nuget"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>""")


def check_snapshot_mismatch(work):
    other = work / "other-source"
    (other / "src").mkdir(parents=True)
    shutil.copy(ROOT / "LICENSE", other)
    shutil.copy(ROOT / "LICENSE-SCOPE.txt", other)
    shutil.copytree(ROOT / "LICENSES", other / "LICENSES")
    (other / "src/README.md").write_bytes(b"different checkout")
    try:
        audit(work / "feed", other, None)
    except RuntimeError as error:
        if str(error) != "README.md":
            raise
    else:
        raise AssertionError("Audit accepted a different checkout's README")


def verify_skill_and_retrieval(work):
    consumer(work, "SkillCreator", [FS], ["samples/SkillCreator/Program.cs", "samples/SkillCreator/Authoring.cs"])
    consumer(work, "FetchPage", [CORE], ["samples/FetchPage/Program.cs", "samples/FetchPage/FetchPage.cs", "samples/FetchPage/Standalone.cs"])
    consumer(work, "SearchWeb", [CORE], [
        "samples/SearchWeb/Program.cs", "samples/SearchWeb/SearchTool.cs",
        "samples/SearchWeb/OllamaSearchTool.cs", "samples/SearchWeb/OllamaRetrieval.cs", "samples/SearchWeb/OllamaFixture.cs"])
    consumer(work, "Retrieval", [CORE], [
        "tests/RetrievalConsumer/Program.cs", "samples/SearchWeb/SearchTool.cs",
        "samples/SearchWeb/OllamaSearchTool.cs", "samples/FetchPage/FetchPage.cs", "samples/FetchPage/Standalone.cs"])


def verify(temp):
    work = Path(temp)
    pack(work, ROOT)
    check_snapshot_mismatch(work)
    consumer(work, "FileSystem", [FS], [
        "tests/FileSystemConsumer/Program.cs", "tests/FileSystemConsumer/EditingTask.cs"])
    consumer(work, "Standalone", [CORE], [
        "samples/Standalone/Program.cs", "samples/AgentFletch.Stdio/EchoClient.cs"])
    consumer(work, "Sqlite", [SQL], [
        "samples/Sqlite/Program.cs", "samples/AgentFletch.Stdio/EchoClient.cs",
        "samples/Todo/TodoTool.cs", "samples/Todo/ChecklistClient.cs"])
    consumer(work, "Fixture", [*PACKAGES, CORE + ".Workers", "Microsoft.Extensions.AI.OpenAI", "OpenAI"], [
        "tests/PackageConsumer/Program.cs", "tests/PackageConsumer/Transport.cs",
        "tests/PackageConsumer/MiddlewareMatrix.cs", "tests/AgentFletch.UnitTests/TestSupport/ScriptedChatClient.cs",
        "tests/PackageConsumer/CatalogComparison.cs",
        "tests/AgentFletch.ChatFixture/ChatServer.cs", "tests/AgentFletch.ChatFixture/Completion.cs",
        "tests/AgentFletch.ChatFixtureTests/Loopback.cs", "samples/AgentFletch.Stdio/StdioHost.cs",
        "samples/AgentFletch.WebSockets/LoopbackHost.cs", "samples/AgentFletch.WebSockets/SocketTransport.cs"])

    from delegation import prepare, verify_cli
    from terminal import stage
    # Delegation restores into its own fresh cache and needs the completed Fixture.
    # Keep shared-cache consumers serial and join before Terminal uses that cache.
    with ThreadPoolExecutor(max_workers=1) as pool:
        samples = pool.submit(verify_skill_and_retrieval, work)
        driver = prepare(work)
        verify_cli(driver, work / "Fixture/bin/Release/net10.0/Fixture.dll")
        samples.result()
    subprocess.run(["dotnet", str(driver), "--phase-b-test", str(stage(work))], check=True, timeout=90)


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as temp:
        verify(temp)
