"""Exercise the isolated .NET publish folder on loopback. Only stdlib is required."""
import base64
from contextlib import contextmanager
import hashlib
import http.client
from http.cookies import SimpleCookie
import json
import os
from pathlib import Path
import re
import socket
import sqlite3
import ssl
import subprocess
import sys
from tempfile import TemporaryDirectory, TemporaryFile
import time
import uuid


class Site:
    def __init__(self, output, data):
        self.output = Path(output).resolve()
        self.data = Path(data).resolve()
        with socket.socket() as sock:
            sock.bind(('127.0.0.1', 0))
            self.port = sock.getsockname()[1]
        self.origin = f'https://localhost:{self.port}'
        self.cookies = SimpleCookie()

    @contextmanager
    def running(self, fixture=None, *, directory=False, checklist=False, hosted=False, personal=False, workspace=None, test_plan=None, research=False, author=None, notes=None, files=None, lab=False, planner=False, schedules=None, prior_reviews=False, diagnostics=None, ollama=False, export=None, link=False, read_sample=None):
        self.cookies.clear()
        env = {k: v for k, v in os.environ.items() if k not in ('AGENTFLETCH_PLANNER', 'AGENTFLETCH_LOCAL_SCHEDULES', 'OLLAMA_API_KEY', 'OPENROUTER_API_KEY', 'AGENTFLETCH_EDITOR', 'AGENTFLETCH_EDITOR_FILES', 'AGENTFLETCH_SKILL_AUTHOR', 'AGENTFLETCH_RESEARCH', 'AGENTFLETCH_DIRECTORY', 'AGENTFLETCH_CHECKLIST', 'AGENTFLETCH_PERSONAL', 'AGENTFLETCH_WORKSPACE', 'AGENTFLETCH_TEST_PLAN', 'AGENTFLETCH_REVIEW_BUDGET')}
        env.pop('AGENTFLETCH_OWNER_EXPORT', None)
        env.pop("AGENTFLETCH_OWNER_LINK", None)
        if link:
            env["AGENTFLETCH_OWNER_LINK"] = "outline-v1"
        if export:
            env['AGENTFLETCH_OWNER_EXPORT'] = export
        executable = self.output / 'AgentFletch.Web.dll'
        if test_plan:
            assert fixture
            env['AGENTFLETCH_TEST_PLAN'] = test_plan
        if workspace:
            assert fixture
            env['AGENTFLETCH_WORKSPACE'] = workspace
        if personal:
            env['AGENTFLETCH_PERSONAL'] = '1'
        if checklist:
            assert fixture
            env['AGENTFLETCH_CHECKLIST'] = '1'
        if directory:
            assert fixture
            env['AGENTFLETCH_DIRECTORY'] = '1'
        if fixture:
            executable = fixture / 'ProviderFixture.dll'
            if not lab and not ollama:
                env.update(OLLAMA_API_KEY='fixture-ollama-secret', OPENROUTER_API_KEY='fixture-router-secret')
        mode = ['--workspace'] if ollama == 'workspace' else ['--gemini'] if ollama == 'gemini' else ['--hosted'] if hosted else ['--loopback'] if ollama == 'loopback' else ['--ollama'] if ollama else []
        if notes:
            assert fixture
            env['AGENTFLETCH_EDITOR'] = notes
            env['OLLAMA_API_KEY'] = 'fixture-note-123'
        if files is not None:
            assert notes
            env['AGENTFLETCH_EDITOR_FILES'] = files
        if author is not None:
            env['AGENTFLETCH_SKILL_AUTHOR'] = author
        if research:
            env['AGENTFLETCH_RESEARCH'] = 'offline-ddgs-v1'
        extra = ['--research', research] if isinstance(research, str) else []
        if read_sample:
            assert fixture and ollama == 'loopback' and not extra
            extra = ["--read-browser", read_sample]
        if prior_reviews:
            assert fixture and personal and workspace and not extra and not hosted
            extra = ["--prior-reviews"]
        if planner:
            env["AGENTFLETCH_PLANNER"] = "weekly-ollama-v1" if planner == "cloud" else "weekly-v1"
        if schedules:
            assert not hosted and not fixture
            env['AGENTFLETCH_LOCAL_SCHEDULES'] = schedules
        if lab:
            assert fixture and not hosted and not extra
            if lab == "catchup":
                env["AGENTFLETCH_LOCAL_SCHEDULES"] = "Echo"
                extra = ["--schedule-catchup"]
            else:
                extra = ["--schedule-fold" if lab == "fold" else "--schedule-lab"]
        env.pop("AGENTFLETCH_LOG", None)
        env.pop("AGENTFLETCH_OTEL", None)
        if diagnostics is not None:
            env["AGENTFLETCH_LOG"] = "json"
            env["AGENTFLETCH_OTEL"] = "local"
        process = subprocess.Popen(['dotnet', executable, *mode, str(self.data) + ("/" if author else ""), str(self.port), *extra],
                                   cwd=self.output, stdout=diagnostics if read_sample else subprocess.DEVNULL, stderr=diagnostics, env=env)
        try:
            for _ in range(150):
                if process.poll() is not None:
                    raise RuntimeError('Published application exited')
                try:
                    self.request('/api/session', 403 if hosted else 200)
                    break
                except ConnectionRefusedError:
                    time.sleep(.1)
            else:
                raise TimeoutError('Host startup')
            self.process = process
            yield self
        finally:
            if process.poll() is None:
                process.terminate()
                assert process.wait(timeout=15) == 0

    @contextmanager
    def observed(self, *private, **settings):
        events = []
        with TemporaryFile() as sink:
            with self.running(diagnostics=sink, **settings):
                code = self.code()
                yield events
            sink.seek(0)
            output = sink.read().decode()
        assert all(value not in output for value in (*private, code, str(self.data)))
        for line in output.splitlines():
            entry = json.loads(line)
            assert entry["Category"] == "AgentFletch.Operations"
            assert entry["Timestamp"].endswith(("Z", "+00:00"))
            events.append((entry["EventId"], entry["State"]))
        runs = [e["RunId"] for kind, e in events if kind == 1001]
        assert runs and len(set(runs)) == len(runs)
        assert all(e["RunId"] in runs for kind, e in events if kind in (1002, 1003))

    def crash(self):
        # Only the disposable host started by this test. Skip graceful shutdown.
        assert self.process.poll() is None
        self.process.kill()
        self.process.wait(timeout=10)

    def code(self):
        return (self.data / 'pairing.txt').read_text().strip()

    def request(self, path, status=200, method='GET', body=None, *, cookies=True,
                origin=True, xsrf=True, upgrade=False, host=None, extra=None, before_body=None):
        # Disposable local dev certificate only. Never follow redirects.
        client = http.client.HTTPSConnection('localhost', self.port, timeout=8,
                                             context=getattr(self, 'tls', None) or ssl._create_unverified_context())
        headers = {'Content-Type': 'application/json'}
        if extra:
            headers.update(extra)
        if host:
            headers['Host'] = host
        if origin is not None:
            headers['Origin'] = self.origin if origin else 'https://untrusted.invalid'
        if cookies:
            headers['Cookie'] = '; '.join(f'{k}={v.value}' for k, v in self.cookies.items())
        if xsrf and '__Host-XSRF-TOKEN' in self.cookies:
            headers['X-XSRF-TOKEN'] = self.cookies['__Host-XSRF-TOKEN'].value
        if upgrade:
            headers.update({'Connection': 'Upgrade', 'Upgrade': 'websocket',
                            'Sec-WebSocket-Version': '13',
                            'Sec-WebSocket-Key': base64.b64encode(os.urandom(16)).decode()})
        try:
            payload = json.dumps(body).encode() if body else None
            if before_body:
                # Kestrel sends Continue when body binding starts, after the first auth check.
                headers.update({'Expect': '100-continue', 'Content-Length': str(len(payload))})
                client.request(method, path, None, headers)
                with client.sock.makefile('rb') as stream:
                    assert stream.readline() == b'HTTP/1.1 100 Continue\r\n'
                    assert stream.readline() == b'\r\n'
                before_body()
                client.send(payload)
            else:
                client.request(method, path, payload, headers)
            response = client.getresponse()
            assert response.status == status, (path, status, response.status)
            for value in response.headers.get_all('Set-Cookie', []):
                self.cookies.load(value)
            if status == 101:
                assert response.headers['Upgrade'].lower() == 'websocket'
                return
            content = response.read()
            if status >= 400:
                assert b'<af-chat' not in content and 'text/html' not in response.headers.get('Content-Type', '')
                return
            return content
        finally:
            client.close()


def verify_notices(output):
    web = Path(__file__).resolve().parents[1]
    notices = output / "notices"
    sources = [web.parent / "LICENSE", web.parent / "LICENSE-SCOPE.txt",
               web.parent / "LICENSES/Apache-2.0.txt", web / "Client/dist/client/3rdpartylicenses.txt",
               *(web / "Notices").glob("*.txt")]
    for source in sources:
        assert source.stat().st_size and (notices / source.name).read_bytes() == source.read_bytes(), source.name

    # SQLitePCLRaw relies on the shipped Apache text even if the project license changes.
    apache = (notices / "Apache-2.0.txt").read_text(encoding="utf-8").encode()
    assert hashlib.sha256(apache).hexdigest() == "c71d239df91726fc519c6eb72d318ec65820627232b2f796219e87dcf35d0ab4"
    angular = (notices / "3rdpartylicenses.txt").read_text(encoding="utf-8")
    assert set(re.findall(r'^Package: (\S+)\nLicense: "([^"]+)"', angular, re.MULTILINE)) == {
        ("@angular/common", "MIT"), ("@angular/core", "MIT"), ("@angular/platform-browser", "MIT"),
        ("highlight.js", "BSD-3-Clause"), ("marked", "MIT"), ("rxjs", "Apache-2.0"), ("tslib", "0BSD")}
    assert (web / "Client/node_modules/marked/LICENSE").read_text(encoding="utf-8").strip() in angular
    assert (web / "Client/node_modules/highlight.js/LICENSE").read_text(encoding="utf-8").strip() in angular

    # DependencyModel 10.0.16 ships this notice with CRLF. Compare the original bytes.
    runtime = (notices / "THIRD-PARTY-NOTICES.TXT").read_bytes()
    assert hashlib.sha256(runtime).hexdigest() == "30223b42688d7bd349b4dcf0008ee14b4f2364a6a7fc504ee2e4276f873c7e20"
    for name, digest in (("OpenTelemetry", "3e8336cb4ab3ad8ecd2433c871648df7da03a2a7d62311896b25a0226a309fd3"),
                         ("DiagnosticSource", "e3a241a6cf35167d82bf7e081de9641c59d10d2dbd8824409817bed31980d407")):
        assert hashlib.sha256((notices / f"{name}-Notices.txt").read_bytes()).hexdigest() == digest
    deps = json.loads((output / "AgentFletch.Web.deps.json").read_bytes())
    packages = {key for key, value in deps["libraries"].items() if value["type"] == "package"}
    inventory = (notices / "README.txt").read_text(encoding="utf-8")
    listed = set(re.findall(r"^\* (\S+)$", inventory, re.MULTILINE))
    assert listed == packages, listed ^ packages
    timers = output / 'TimerNotices'
    assert (timers / 'Timer-notices.txt').read_bytes() == (web.parent / 'src/AgentFletch.Scheduling.Quartz/Timer-notices.txt').read_bytes()
    for name in ('Apache-2.0.txt','Runtime-MIT.txt','Runtime-Notices.txt','HealthChecks-Notices.txt'):
        assert (timers / name).stat().st_size



def reject_editor(site):
    env = {k: v for k, v in os.environ.items()
           if not k.startswith("AGENTFLETCH_") and k not in ("OLLAMA_API_KEY", "OPENROUTER_API_KEY")}
    for directory in (site.data / "edits", site.data / "edits" / "qa"):
        directory.mkdir(mode=0o700)
    for files in ("", "a.txt,a.txt", "../a.txt", "A.txt", "a.txt,", ".hidden.txt", "api-key.txt", "con.txt",
                  "kubeconfig.txt", "app-config.txt", "kubeconfig-backup.txt", "a.md",
                  "a.txt,b.txt,c.txt,d.txt,e.txt,f.txt,g.txt,h.txt,i.txt"):
        result = subprocess.run(["dotnet", site.output / "AgentFletch.Web.dll", site.data, str(site.port)],
                                cwd=site.data, env=env | {"AGENTFLETCH_EDITOR": "qa", "OLLAMA_API_KEY": "synthetic",
                                "AGENTFLETCH_EDITOR_FILES": files}, capture_output=True, timeout=15)
        assert result.returncode and b"Invalid editor allowlist" in result.stderr, files


def reject_authoring(site):
    env = {k: v for k, v in os.environ.items()
           if not k.startswith('AGENTFLETCH_') and k not in ('OLLAMA_API_KEY', 'OPENROUTER_API_KEY')}
    parent = site.data / 'drafts'
    parent.mkdir(mode=0o700)
    outside = site.data / 'outside'
    outside.mkdir(mode=0o700)
    root = parent / 'ddgs-docs'
    root.symlink_to(outside, target_is_directory=True)

    def rejected(name, reason):
        result = subprocess.run(['dotnet', site.output / 'AgentFletch.Web.dll', site.data, str(site.port)],
                                cwd=site.data, env=env | {'AGENTFLETCH_SKILL_AUTHOR': name},
                                capture_output=True, timeout=15)
        assert result.returncode and reason in result.stderr

    rejected('../outside', b'Unsupported draft name')
    rejected('.hidden', b'Unsupported draft name')
    rejected('ddgs-docs', b'Expected private draft directories')
    rejected('ddgs-docs-ollama-v1', b'Skill proposals require configured Ollama')
    assert not list(outside.iterdir())
    root.unlink()
    root.mkdir()
    root.chmod(0o755)
    rejected('ddgs-docs', b'Expected private draft directories')
    assert not list(root.iterdir())


def reject_catalogs(site):
    # Launch the production entry point without provider credentials.
    env = {k: v for k, v in os.environ.items()
           if not k.startswith('AGENTFLETCH_') and k not in ('OLLAMA_API_KEY', 'OPENROUTER_API_KEY')}
    env.update(AGENTFLETCH_PERSONAL='1', AGENTFLETCH_WORKSPACE='docs')
    (site.data / 'workspaces' / 'docs').mkdir(parents=True)
    catalog = site.data / 'agents.json'
    entry = dict(name='Analyst', skill='project-brief-v1')
    valid = dict(version=1, workspace='docs', agents=[entry])

    def rejected():
        result = subprocess.run(['dotnet', site.output / 'AgentFletch.Web.dll', site.data, str(site.port)],
                                cwd=site.data, env=env, capture_output=True, timeout=15)
        assert result.returncode and b'Invalid agents.json' in result.stderr

    for changes in [dict(workspace='other'), dict(agents=[entry | dict(skill='../other')]),
                    dict(agents=[entry, entry | dict(name='analyst')]), dict(agents=[entry | dict(tools=['write_file'])])]:
        catalog.write_text(json.dumps(valid | changes))
        rejected()
    for grant in [dict(skills=[]), dict(skills=["unknown"]), dict(skills=[entry["skill"]] * 2),
                  dict(skills=[entry["skill"]], skill=None), dict(skill=entry["skill"])]:
        catalog.write_text(json.dumps(dict(version=2, workspace="docs", agents=[dict(name="Analyst", **grant)])))
        rejected()
    parent = dict(name="QA Lead", skills=["test-plan-v1"])
    child = dict(name="Analyst", skills=["project-brief-v1"])
    link = dict(parent="QA Lead", child="Analyst", workspace="docs")
    for changes in [dict(child="Unknown"), dict(workspace="wrong"), dict(child="QA Lead"), dict(path="/tmp")]:
        catalog.write_text(json.dumps(dict(version=2, workspace="docs", agents=[parent, child], linked=link | changes)))
        rejected()
    for changes in [dict(workspace="wrong"), dict(child="Unknown"), dict(detached=False)]:
        catalog.write_text(json.dumps(dict(version=2, workspace="docs", agents=[parent, child],
                                           linked=link, detached=link | changes)))
        rejected()
    catalog.write_text(json.dumps(dict(version=2, workspace="docs", agents=[parent, child],
                                       handoff=link | dict(historyExchanges=1))))
    rejected()
    catalog.write_text('{"version":1,' + json.dumps(valid)[1:])
    rejected()
    catalog.unlink()
    source = site.data / 'other.json'
    source.write_text(json.dumps(valid))
    catalog.symlink_to(source)
    rejected()


def schedule_permissions(site, draft):
    api = '/api/schedules'
    def pair():
        site.request('/api/session', 204, 'POST', {'code': site.code()})

    def save(agent, status=200):
        request = dict(operation=str(uuid.uuid4()), version=0, draft=draft | dict(agent=agent))
        data = site.request(api + '/save', status, 'POST', request)
        if data:
            return api + '/' + json.loads(data)['id']

    def state(path):
        return json.loads(site.request(path + '/history/0'))

    def approve(path, status=204):
        site.request(path + '/script/approve', status, 'POST',
                     dict(operation=str(uuid.uuid4()), version=state(path)['version'], minutes=10))

    with site.running():
        pair()
        legacy = save('Echo')
    with site.running(schedules='Echo'):
        pair()
        assert not state(legacy)['available']
        approve(legacy, 409)
        save('Outline', 400)
        current = save('Echo')
        approve(current)
        assert state(current)['script']['valid']
    with site.running(schedules='Outline'):
        pair()
        assert not state(current)['available']
        approve(current, 409)
    with site.running(schedules='Echo'):
        pair()
        assert state(current)['script']['permit'] is None
        approve(current)
    with site.running():
        pair()
        assert state(current)['script'] is None
    with site.running(schedules='Echo'):
        pair()
        assert state(current)['script']['permit'] is None
        assert not state(legacy)['available']


def definitions(site):
    api = '/api/definitions'
    get = site.request
    def pair():
        get('/api/session')
        get('/api/session', 204, 'POST', {'code': site.code()})
    body = dict(name='Note maker', instructions='private-sentinel', profileId='outline-v1')
    with site.running():
        get(api, 401)
        pair()
        get(api, 403, 'POST', body, origin=False)
        get(api, 403, 'POST', body, xsrf=False)
        for extra in [dict(profileId='cloud'), dict(name='bad/path'), dict(instructions='x' * 8193),
                      dict(tools=['glob']), dict(workspace='root'), dict(instructions=None)]:
            get(api, 400, 'POST', body | extra)
        first = json.loads(get(api, 200, 'POST', body))
        item = api + '/' + first['id']
        assert json.loads(get(item))['instructions'] == body['instructions']
        for path in (api, '/api/agents/details', '/api/threads'):
            assert b'private-sentinel' not in get(path)
        get('/api/threads', 400, 'POST', dict(agentId=first['binding'], modelId='cloud'))
        old = json.loads(get('/api/threads', 200, 'POST', dict(agentId=first['binding'])))
        get('/ws/' + old['id'], 101, upgrade=True)
        edit = body | dict(expectedBinding=first['binding'], name='New name')
        second = json.loads(get(item, 200, 'POST', edit))
        assert first['id'] == second['id'] and first['binding'] != second['binding']
        get(item, 409, 'POST', edit)
        get(item + '/archive', 409, 'POST', dict(expectedBinding=first['binding']))
        get('/api/threads', 409, 'POST', dict(agentId=first['binding']))
        get('/ws/' + old['id'], 404, upgrade=True)
        new = json.loads(get('/api/threads', 200, 'POST', dict(agentId=second['binding'])))
        get(item + '/archive', 401, 'POST', dict(expectedBinding=second['binding']),
            before_body=lambda: get('/api/session', 204, 'DELETE'))
        get(item, 401)
    from unittest.mock import patch
    with patch.dict(os.environ, AGENTFLETCH_OWNER_AGENTS='off'), site.running():
        pair()
        assert json.loads(get(api))['profiles'] == []
        get(api, 409, 'POST', body)
        get('/ws/' + new['id'], 404, upgrade=True)
        assert all(t['archived'] for t in json.loads(get('/api/threads')))
    with site.running():
        pair()
        assert json.loads(get(api))['agents'] == [second]
        get(item + '/archive', 200, 'POST', dict(expectedBinding=second['binding']))
        retired = json.loads(get(item))['agent']
        assert retired['archived']
        get(item, 409, 'POST', edit | dict(expectedBinding=retired['binding']))
    with site.running():
        pair()
        assert not json.loads(get(api))['agents']
        assert all(t['archived'] for t in json.loads(get('/api/threads')))
        get('/ws/' + new['id'], 404, upgrade=True)


def reader_export(site):
    revision = uuid.uuid4().hex
    folder = site.data / 'owner-exports' / revision / 'manual'
    folder.mkdir(parents=True)
    return f'manual:{revision}:project-brief-v1,test-plan-v1', folder


def reader_permissions(site):
    api = '/api/definitions'
    get = site.request
    export, _ = reader_export(site)
    def pair():
        get('/api/session')
        get('/api/session', 204, 'POST', {'code': site.code()})
    with site.running(export=export):
        get(api, 401)
        pair()
        menu = json.loads(get(api))['menu']
        assert menu['alias'] == 'manual' and menu['skills'] == ['project-brief-v1', 'test-plan-v1']
        fields = dict(name='Reader', profileId='outline-v1', instructions='text', generation=menu['generation'],
                      alias='manual', skill='')
        review = api + '/review'
        get(review, 403, 'POST', fields, origin=False)
        get(review, 403, 'POST', fields, xsrf=False)
        for bad in [dict(alias='../manual'), dict(skill='delegation-v1'), dict(tools=['write_file'])]:
            get(review, 400, 'POST', fields | bad)
        get(api, 400, 'POST', fields)
        get(api, 409, 'POST', fields | dict(ticket='forged'))
        ticket = json.loads(get(review, 200, 'POST', fields))['ticket']
        commit = fields | dict(ticket=ticket)
        get(api, 409, 'POST', commit | dict(skill='test-plan-v1'))
        get(api, 409, 'POST', commit | dict(instructions='changed'))
        get(api, 403, 'POST', commit, xsrf=False)
        assert not json.loads(get(api))['agents']
        saved = json.loads(get(api, 200, 'POST', commit))
        get(api, 409, 'POST', commit)
        target = dict(agentId=saved['binding'])
        thread = json.loads(get('/api/threads', 200, 'POST', target))
        pending = json.loads(get(review, 200, 'POST', fields))['ticket']
        get(api, 401, 'POST', fields | dict(ticket=pending),
            before_body=lambda: get('/api/session', 204, 'DELETE'))
        pair()
        get(api, 409, 'POST', fields | dict(ticket=pending))
        get('/api/threads', 409, 'POST', target)
        get('/ws/' + thread['id'], 404, upgrade=True)
        assert json.loads(get(api))['agents'][0]['retired']
        assert saved['binding'].encode() not in get('/api/agents/details')
    with site.running(export=export):
        pair()
        get(review, 409, 'POST', fields)
        assert json.loads(get('/api/threads'))[0]['archived']
    with site.running():
        pair()
        assert json.loads(get(api))['menu'] is None
        assert b'manual' not in get(api)
        get(review, 409, 'POST', fields)
        get(api + '/' + saved['id'] + '/archive', 200, 'POST', dict(expectedBinding=saved['binding']))


def verify(site):
    if sys.platform == 'linux':
        with TemporaryDirectory() as isolated:
            reader_permissions(Site(site.output, isolated))
    with TemporaryDirectory() as isolated:
        definitions(Site(site.output, isolated))
    verify_notices(site.output)
    for skill in [Path('Skills/test-plan-v1/SKILL.md'), Path('SharedSkills/project-brief-v1/SKILL.md')]:
        assert (site.output / skill).read_bytes() == (Path(__file__).resolve().parents[1] / 'Host' / skill).read_bytes()
    files = [str(p.relative_to(site.output / 'wwwroot')) for p in (site.output / 'wwwroot').rglob('*')]
    assert files.count('starship.svg') == 1
    files.remove('starship.svg')
    worker, = [name for name in files if re.fullmatch(r"worker-[\w-]+\.js", name)]
    files.remove(worker)
    assert len(files) == 3 and all(re.fullmatch(r'index\.html|main-[\w-]+\.js|styles-[\w-]+\.css', p) for p in files)
    with site.running():
        get = site.request
        assert get('/starship.svg', 200) == (Path(__file__).resolve().parents[1] / 'Client/src/starship.svg').read_bytes()
        get('/', 403, host='untrusted.invalid')
        get('/api/agents', 401)
        get('/api/agents/details', 401)
        get('/api/models', 401)
        code = {'code': site.code()}
        get('/api/session', 403, 'POST', code, xsrf=False)
        get('/api/session', 403, 'POST', code, origin=False)
        get('/api/session', 204, 'POST', code)
        get('/api/session', 401, 'POST', code)
        # The local planner may preview but cannot execute or enable schedules.
        draft = dict(title="Quarter hour", instruction="Synthetic only", agent="Echo", timeout=20,
                     zone="UTC", time="09:00", days=[], gap="skip", repeat="earlier",
                     interval=15, anchor="2026-01-01T00:00")
        preview = json.loads(get("/api/schedules/preview", 200, "POST", draft))
        assert len(preview["slots"]) == 5 and preview["effective"] == 2
        get("/api/schedules/preview", 400, "POST", {**draft, "interval": -1})
        get("/api/schedules/preview", 400, "POST", {**draft, "anchor": "invalid"})
        assert not (site.data / 'timers.sqlite').exists()
        assert not json.loads(get('/api/schedules/page/0'))['scripts']
        get('/TimerNotices/Timer-notices.txt', 404)
        owner = site.cookies['__Host-Fletch']
        assert owner['secure'] and owner['httponly'] and owner['samesite'].lower() == 'strict'
        assert json.loads(get('/api/agents')) == ['Outline', 'Echo', 'Task review', 'Workshop planner', 'Background workshop', 'Assistant', 'Editor', 'Checklist']
        details = json.loads(get('/api/agents/details'))
        assert [d['agent'] for d in details] == json.loads(get('/api/agents'))
        assert details[0]['modelIds'] == [] and details[0]['direct'] == details[0]['deferred'] == 'None'
        assert all(not d['workspace'] and not d['skills'] for d in details)
        options = json.loads(get('/api/models'))
        assert details[5]['modelIds'] == [item['id'] for item in options]
        assert len(options) == 3 and not any(option['configured'] for option in options)
        for option in options:
            assert set(option) == {'id', 'provider', 'model', 'label', 'configured'}
            get('/api/threads', 409, 'POST', {'agentId': 'Assistant', 'modelId': option['id']})
        for invalid in [{'agentId': 'Assistant'}, {'agentId': 'Editor', 'modelId': 'unknown'},
                        {'agentId': 'Echo', 'modelId': options[0]['id']},
                        {'agentId': 'Outline', 'endpoint': 'https://example.invalid'}]:
            get('/api/threads', 400, 'POST', invalid)
        assert json.loads(get('/api/threads')) == []
        for path in ['/api/unknown', '/ws/wrong', '/notices/README.txt', '/3rdpartylicenses.txt',
                     '/Creator/draft.py', '/Creator/skill-creator/SKILL.md', '/agents.json', '/SharedSkills/project-brief-v1/SKILL.md', '/pairing.txt', '/agentfletch.db', '/.env', '/src/main.ts', '/appsettings.json', '/main.js.map']:
            get(path, 404)
        get('/api/threads', 403, 'POST', {'agentId': 'Echo'}, xsrf=False)
        get('/api/threads', 403, 'POST', {'agentId': 'Echo'}, origin=None)
        get('/api/threads', 400, 'POST', {'agentId': 'unknown'})
        thread = json.loads(get('/api/threads', 200, 'POST', {'agentId': 'Echo'}))
        assert get('/t/' + thread['id']) == get('/') and b'<af-chat' in get('/')
        queue = '/api/threads/' + thread['id'] + '/queue'
        drain = '/api/threads/' + thread['id'] + '/drain'
        recover = '/api/threads/' + thread['id'] + '/recover'
        get(queue, 401, cookies=False)
        snapshot = json.loads(get(queue))
        assert not snapshot['steering'] and not snapshot['followUp']
        request = {'snapshot': snapshot['snapshot']}
        get(recover, 403, 'POST', request, xsrf=False)
        get(recover, 403, 'POST', request, origin=False)
        get(recover, 409, 'POST', request)
        get(drain, 403, 'POST', request, xsrf=False)
        get(drain, 403, 'POST', request, origin=False)
        get(drain, 409, 'POST', request)
        path = '/ws/' + thread['id']
        get(path, 401, upgrade=True, cookies=False)
        get(path, 403, upgrade=True, origin=False)
        get(path, 403, upgrade=True, origin=None)
        get('/ws/' + str(uuid.uuid4()), 404, upgrade=True)
        get(path, 101, upgrade=True, xsrf=False)
        get('/api/threads', 401, 'POST', {'agentId': 'Echo'},
            before_body=lambda: get('/api/session', 204, 'DELETE'))
        assert len(list(site.data.glob('*.thread'))) == 1
        with sqlite3.connect(f"file:{site.data}/agentfletch.db?mode=ro", uri=True) as db:
            assert db.execute("SELECT Id FROM Threads").fetchall() == [(thread['id'].upper(),)]
        get(recover, 401, 'POST', request)
        get(path, 401, upgrade=True)
    with site.running():
        get('/api/session', 204, 'POST', {'code': site.code()})
        assert json.loads(get('/api/threads')) == [thread]
        (site.data / (thread['id'] + '.thread')).write_text('Outline')
        assert json.loads(get('/api/threads')) == []
        get(queue, 404)
        get(recover, 404, 'POST', request)
        get(drain, 404, 'POST', request)
        get(path, 404, upgrade=True)
        get('/api/threads', 400, 'POST', {'agentId': 'Reviewer'})
        review = json.loads(get('/api/threads', 200, 'POST', {'agentId': 'Task review'}))
        assert review['kind'] == 'handoff'
        root = '/api/threads/' + review['id']
        get('/ws/' + review['id'], 404, upgrade=True)
        get(root + '/queue', 404)
        for operation in ['/recover', '/drain']:
            get(root + operation, 404, 'POST', request)
        get('/api/threads/' + str(uuid.uuid4()) + '/review', 404)
        (site.data / (thread['id'] + '.thread')).write_text('handoff:Lead')
        get('/api/threads/' + thread['id'] + '/review', 404)
        endpoint = root + '/review'
        proposal = {'snapshot': json.loads(get(endpoint))['snapshot'], 'message': 'Review'}
        get(endpoint + '/prompt', 403, 'POST', proposal, xsrf=False)
        get(endpoint + '/prompt', 403, 'POST', proposal, origin=False)
        get(endpoint + '/prompt', 400, 'POST', {**proposal, 'message': 'X' * 4001})
        get(endpoint + '/prompt', 409, 'POST', request)
        get(root + '/plan', 404)
        get('/api/threads', 400, 'POST', {'agentId': 'Supplies'})
        planner = json.loads(get('/api/threads', 200, 'POST', {'agentId': 'Workshop planner'}))
        assert planner['kind'] == 'linked'
        plan = '/api/threads/' + planner['id'] + '/plan'
        get('/ws/' + planner['id'], 404, upgrade=True)
        for suffix in ['/queue', '/review']:
            get('/api/threads/' + planner['id'] + suffix, 404)
        launch = {'snapshot': json.loads(get(plan))['snapshot'], 'message': '1000'}
        get(plan + '/wait', 403, 'POST', launch, xsrf=False)
        get(plan + '/wait', 403, 'POST', launch, origin=False)
        get(plan + '/wait', 400, 'POST', launch)
        background = json.loads(get('/api/threads', 200, 'POST', {'agentId': 'Background workshop'}))
        detached = '/api/threads/' + background['id'] + '/background'
        get('/ws/' + background['id'], 404, upgrade=True)
        get(plan.replace('/plan', '/background'), 404)
        get(detached + '/detach', 403, 'POST', launch, xsrf=False)
        get(detached + '/detach', 403, 'POST', launch, origin=False)
        get(detached + '/detach', 409, 'POST', launch)
        get('/api/session', 204, 'DELETE')
        get(detached, 401)
        get('/api/agents/details', 401)
        get(detached + '/cancel', 401, 'POST', launch)
        get(plan, 401)
        get(plan + '/wait', 401, 'POST', launch)
        get(endpoint, 401)
        get(endpoint + '/prompt', 401, 'POST', proposal)
    with site.running(personal=True):
        get('/api/session')
        get('/api/session', 204, 'POST', {'code': site.code()})
        assert json.loads(get('/api/agents'))[0] == 'Personal assistant'
        get('/api/threads', 409, 'POST', {'agentId': 'Personal assistant', 'modelId': 'v1/ollama/gpt-oss:120b'})
    if sys.platform == 'linux':
        with TemporaryDirectory() as isolated:
            schedule_permissions(Site(site.output, isolated), draft)
        from owner_link import api as verify_link
        with TemporaryDirectory() as isolated:
            verify_link(Site(site.output, isolated))
        reject_editor(site)
        reject_authoring(site)
        reject_catalogs(site)
    print('Published SPA, API, private catalog, restart, XSRF and WSS admission verified')


if __name__ == '__main__':
    with TemporaryDirectory() as folder:
        verify(Site(sys.argv[1], folder))
