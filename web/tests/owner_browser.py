"""Disposable loopback TLS gateway simulator. Never use as a hosting proxy."""
import asyncio
from contextlib import contextmanager
import os
from pathlib import Path
import secrets
import shutil
import sqlite3
import ssl
import subprocess
import sys
import time
from tempfile import TemporaryDirectory
from threading import Thread
from unittest.mock import patch

from playwright.sync_api import expect, sync_playwright

from browser import button, editor, pair, state, start, snapshot, NOTES
from published import Site

HOST = 'owner.test'
ORIGIN = 'https://' + HOST
HEADER = 'X-AgentFletch-Admission'


@contextmanager
def gateway(site, home):
    # Separate trust store for this browser only. The gateway verifies Kestrel's
    # localhost certificate even though the application's Host is owner.test.
    def run(*args):
        subprocess.run(args, cwd=home, check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)

    run('dotnet', 'dev-certs', 'https', '-ep', str(home / 'local.pem'), '--format', 'PEM')
    run('openssl', 'req', '-x509', '-newkey', 'rsa:2048', '-nodes', '-days', '1',
        '-subj', '/CN=' + HOST, '-addext', 'subjectAltName=DNS:' + HOST,
        '-keyout', 'key.pem', '-out', 'edge.pem')
    db = home / '.pki/nssdb'
    db.mkdir(parents=True)
    run('certutil', '-N', '-d', 'sql:' + str(db), '--empty-password')
    run('certutil', '-A', '-d', 'sql:' + str(db), '-n', 'preview', '-t', 'P,,', '-i', 'edge.pem')
    edge = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    edge.load_cert_chain(home / 'edge.pem', home / 'key.pem')
    upstream = ssl.create_default_context(cafile=home / 'local.pem')

    async def copy(reader, writer):
        while chunk := await reader.read(65536):
            writer.write(chunk)
            await writer.drain()

    async def handle(reader, writer):
        target = None
        try:
            head = await reader.readuntil(b'\r\n\r\n')
            # One request per connection except for WebSocket upgrade.
            if HEADER.lower().encode() in head.lower():
                return
            if b'upgrade: websocket' not in head.lower():
                head = b'\r\n'.join(line for line in head.split(b'\r\n') if not line.lower().startswith(b'connection:'))
                head = head[:-2] + b"Connection: close\r\n\r\n"
            response, target = await asyncio.open_connection('127.0.0.1', site.port, ssl=upstream, server_hostname='localhost')
            target.write(head[:-2] + f'{HEADER}: {site.proof}\r\n\r\n'.encode())
            tasks = [asyncio.create_task(copy(reader, target)), asyncio.create_task(copy(response, writer))]
            await asyncio.wait(tasks, return_when=asyncio.FIRST_COMPLETED)
            for task in tasks:
                task.cancel()
            await asyncio.gather(*tasks, return_exceptions=True)
        except (OSError, asyncio.IncompleteReadError):
            pass
        finally:
            writer.close()
            if target:
                target.close()

    loop = asyncio.new_event_loop()
    server = loop.run_until_complete(asyncio.start_server(handle, '127.0.0.1', 0, ssl=edge))
    thread = Thread(target=loop.run_forever)
    thread.start()
    try:
        yield server.sockets[0].getsockname()[1]
    finally:
        loop.call_soon_threadsafe(loop.stop)
        thread.join()
        server.close()
        async def cleanup():
            pending = asyncio.all_tasks() - {asyncio.current_task()}
            for task in pending:
                task.cancel()
            await asyncio.gather(*pending, return_exceptions=True)
        loop.run_until_complete(cleanup())
        loop.close()


def check(site, browser):
    dll = site.output / 'AgentFletch.Web.dll'
    config = dict(AGENTFLETCH_HOST_ORIGIN=ORIGIN, AGENTFLETCH_HOST_PROOF=site.proof)
    env = {k: v for k, v in os.environ.items() if not k.startswith('AGENTFLETCH_')
           and k not in ('OLLAMA_API_KEY', 'OPENROUTER_API_KEY')}

    def launch(args, settings, failure=None):
        result = subprocess.run(['dotnet', dll, *args], env={**env, **settings}, cwd=site.data,
                                stdout=subprocess.DEVNULL, stderr=subprocess.PIPE, timeout=15)
        assert site.proof.encode() not in result.stderr
        if failure:
            assert result.returncode and failure in result.stderr
        else:
            assert result.returncode == 0

    init = ['--init-host', site.data]
    run = ['--hosted', site.data, str(site.port)]
    launch(run, config, b'Invalid hosted storage')
    launch(init, dict(config, AGENTFLETCH_HOST_ORIGIN='http://owner.test'), b'Invalid owner gateway')
    site.data.chmod(0o750)
    launch(init, config, b'Invalid hosted storage')
    site.data.chmod(0o700)
    launch(init, config)
    launch(init, config, b'Invalid hosted storage')
    launch([site.data, str(site.port)], {'OLLAMA_API_KEY': 'fake'}, b'Invalid hosted storage')
    launch(run, {}, b'Invalid owner gateway')
    launch(run, dict(config, OLLAMA_API_KEY='fake'), b'Hosted provider configuration')
    launch(run, dict(config, AGENTFLETCH_HOST_ORIGIN='https://another.test'), b'binding mismatch')

    for invalid in [
        dict(AGENTFLETCH_HOST_MODEL='unknown', AGENTFLETCH_HOST_LIMIT='4', OLLAMA_API_KEY='fake'),
        dict(AGENTFLETCH_HOST_MODEL='v1/ollama/gpt-oss:120b', AGENTFLETCH_HOST_LIMIT='4'),
        dict(AGENTFLETCH_HOST_MODEL='v1/ollama/gpt-oss:120b', AGENTFLETCH_HOST_LIMIT='0', OLLAMA_API_KEY='fake'),
        dict(AGENTFLETCH_CHECKLIST='1'),
        dict(AGENTFLETCH_HOST_MODEL='v1/ollama/gpt-oss:120b', AGENTFLETCH_HOST_LIMIT='4',
             OLLAMA_API_KEY='fake', OPENROUTER_API_KEY='fake')
    ]:
        launch(run, {**config, **invalid}, b'Hosted provider configuration')
    assert site.data.stat().st_mode & 0o777 == 0o700
    assert (site.data / 'agentfletch.db').stat().st_mode & 0o777 == 0o600

    def receipt(directory):
        with sqlite3.connect(f"file:{directory}/agentfletch.db?mode=ro", uri=True) as db:
            rows = db.execute("SELECT * FROM ToolInvocations WHERE Name='write_todo'").fetchall()
            assert len(rows) == 1
            assert db.execute("SELECT COUNT(*) FROM ToolInvocations WHERE Name='write_todo' AND Status=3").fetchone() == (1,)
            return rows[0]

    context = browser.new_context(viewport={'width': 1280, 'height': 820}, has_touch=True)
    tab = context.new_page()
    sockets = []
    tab.on('websocket', lambda ws: sockets.append(ws.url))
    with patch.dict(os.environ, {**env, **config}, clear=True), site.running(hosted=True):
        launch(run, config, b'owner.lock')
        proof = {HEADER: site.proof}
        site.request('/', 403, host=HOST)
        site.request('/', 403, host=HOST, extra={HEADER: 'wrong'})
        site.request('/', 403, host='other.test', extra=proof)
        for name in ('Forwarded', 'X-Forwarded-Host'):
            site.request('/', 403, host=HOST, extra={**proof, name: 'untrusted'})
        site.request('/api/threads', 401, host=HOST, extra=proof)
        site.request('/api/session', 403, method='POST', host=HOST, extra=proof, xsrf=False)
        tab.goto(ORIGIN)
        pair(tab, site)
        state(tab, 'Ready')
        tab.get_by_label('Agent', exact=True).select_option('Outline')
        start(tab)
        state(tab, 'Ready')
        first = tab.url
        assert sockets[-1] == first.replace('https://', 'wss://').replace('/t/', '/ws/')
        endpoint = '/ws/' + first.split('/')[-1]
        for origin, status in [(None, 403), (False, 403), (True, 401)]:
            site.request(endpoint, status, host=HOST, upgrade=True, origin=origin, extra=proof)
        button(tab, '＋ New chat').click()
        tab.get_by_label('Agent', exact=True).select_option('Checklist')
        editor(tab).fill('Plan\nReview slides\nSend invitations')
        button(tab, 'Send').click()
        expect(tab.locator('.checklist li')).to_have_count(2)
        state(tab, 'Ready')
        saved = snapshot(tab)['checklist']
        assert saved['version'] == 1
        second = tab.url
        assert first != second
        original = receipt(site.data)
        button(tab, '＋ New chat').click()
        tab.get_by_label('Agent', exact=True).select_option('Task review')
        button(tab, 'Start task review').click()
        state(tab, 'Lead · Ready')
        tab.get_by_label('Task list').fill('Book studio @Mia\nCheck projector\nPrint badges @Jo')
        button(tab, 'Review tasks').click()
        state(tab, 'Reviewer · Working')
        state(tab, 'Lead · Ready')
        expect(tab.get_by_text('2 of 3 tasks have an owner. Add an @owner to line 2.', exact=True)).to_have_count(1)

    # Both processes are stopped. Copy all state, including any SQLite sidecars.
    backup = site.data.parent / 'backup'
    shutil.copytree(site.data, backup)
    assert receipt(backup) == original
    with TemporaryDirectory() as damaged:
        copy = shutil.copytree(backup, Path(damaged) / 'state')
        database = copy / 'agentfletch.db'
        database.write_bytes(b'')
        for blank in (True, False):
            if not blank:
                with sqlite3.connect(database) as empty:
                    empty.execute('VACUUM')
                assert database.stat().st_size > 0
            before = database.read_bytes()
            launch(['--hosted', copy, str(site.port)], config, b'Missing store migration history')
            assert database.read_bytes() == before

    with patch.dict(os.environ, {**env, **config}, clear=True), site.running(hosted=True):
        tab.set_viewport_size({'width': 390, 'height': 844})
        tab.goto(second)
        pair(tab, site)
        state(tab, 'Ready')
        assert snapshot(tab)['checklist'] == saved
        assert receipt(site.data) == original
        expect(tab.locator('article.user')).to_have_count(1)
        tab.goto(first)
        state(tab, 'Ready')
        expect(tab.locator('article.user')).to_have_text(NOTES)
        expect(tab.locator('.checklist')).to_have_count(0)
        button(tab, 'Conversations').tap()
        button(tab, 'Sign out').tap()
        expect(tab.get_by_label('Pairing code')).to_be_visible()
        assert tab.evaluate("async () => (await fetch('/api/threads')).status") == 401
    with TemporaryDirectory() as scratch:
        restored = Site(site.output, shutil.copytree(backup, Path(scratch) / 'restore'))
        restored.port = site.port
        with patch.dict(os.environ, {**env, **config}, clear=True), restored.running(hosted=True):
            tab.goto(second)
            pair(tab, restored)
            state(tab, 'Ready')
            assert snapshot(tab)['checklist'] == saved
            expect(tab.locator('article.user')).to_have_count(1)
            assert receipt(restored.data) == original
    context.close()


def provider(site, browser, fixture):
    # Only the offline fixture receives synthetic credentials. No live transport.
    route = 'v1/ollama/gpt-oss:120b'
    settings = dict(AGENTFLETCH_HOST_ORIGIN=ORIGIN, AGENTFLETCH_HOST_PROOF=site.proof,
                    AGENTFLETCH_HOST_MODEL=route, AGENTFLETCH_HOST_LIMIT='6')
    log = site.data / 'dispatches'
    hold = site.data / 'dispatches.hold'
    context = browser.new_context(viewport={'width': 1100, 'height': 760})
    tab, peer = context.new_page(), context.new_page()

    def send(page, prompt):
        editor(page).fill(prompt)
        button(page, 'Send').click()
        expect(page.locator('article.user').last).to_have_text(prompt, timeout=15000)

    def used(n):
        assert log.read_text().splitlines() == ['Ollama'] * n
        assert (site.data / 'owner.lock').read_bytes() == bytes([2]) + bytes([1])*n + bytes(10000-n)

    with patch.dict(os.environ, settings), site.running(fixture, hosted=True):
        tab.goto(ORIGIN)
        pair(tab, site)
        state(tab, 'Ready')
        expect(tab.get_by_label('Agent', exact=True)).to_have_value('Assistant')
        expect(tab.get_by_label('Model', exact=True)).to_have_value(route)
        assert tab.get_by_label('Model', exact=True).locator('option:enabled').count() == 1
        assert 'Cloud checklist' not in tab.get_by_label('Agent', exact=True).inner_text()
        send(tab, 'Plan')
        expect(tab.locator('article:not(.user)').last).to_contain_text('Ollama Assistant ready')
        state(tab, 'Ready')
        first = tab.url
        button(tab, '＋ New chat').click()
        send(tab, 'Missing')
        state(tab, 'Ready')
        assert snapshot(tab)['status'] == 'Failed'
        used(2)

    with patch.dict(os.environ, settings), site.running(fixture, hosted=True, checklist=True):
        tab.goto(ORIGIN)
        pair(tab, site)
        state(tab, 'Ready')
        peer.goto(ORIGIN)
        state(peer, 'Ready')
        agent = tab.get_by_label('Agent', exact=True)
        agent.select_option('Cloud checklist')
        send(tab, 'Answer only')
        state(tab, 'Ready')
        assert snapshot(tab)['hostRemaining'] == 3
        button(tab, '＋ New chat').click()
        agent.select_option('Cloud checklist')
        send(tab, 'Hold')
        until = time.monotonic() + 10
        while len(log.read_text().splitlines()) < 4:
            assert time.monotonic() < until
            time.sleep(.025)
        button(tab, 'Stop').click()
        state(tab, 'Ready')
        assert snapshot(tab)['hostRemaining'] == 2
        button(tab, '＋ New chat').click()
        agent.select_option('Cloud checklist')
        hold.touch()
        send(tab, 'Plan packing.')
        until = time.monotonic() + 10
        while not (site.data / 'dispatches.waiting').exists():
            assert time.monotonic() < until
            time.sleep(.025)
        # This tab still sees capacity. The host must protect the pending tool continuation.
        send(peer, 'Competing')
        state(peer, 'Ready')
        assert snapshot(peer)['status'] == 'Failed'
        used(5)
        hold.unlink()
        state(tab, 'Ready')
        expect(tab.locator('article:not(.user)').last).to_contain_text('Packing planned.')
        saved = snapshot(tab)
        assert saved['checklist']['version'] == 1 and saved['directoryUsage']['receipts'] == 1
        assert saved['hostRemaining'] == 0
        plan = tab.url
        used(6)

    # Re-enter offline mode, then increase the lifetime ceiling by one.
    offline = {key: value for key, value in settings.items() if key.endswith(('ORIGIN', 'PROOF'))}
    with patch.dict(os.environ, offline), site.running(hosted=True):
        tab.goto(plan)
        pair(tab, site)
        state(tab, 'Read only')
        used(6)
    settings['AGENTFLETCH_HOST_LIMIT'] = '7'
    with patch.dict(os.environ, settings), site.running(fixture, hosted=True, checklist=True):
        tab.set_viewport_size({'width': 390, 'height': 844})
        tab.goto(plan)
        pair(tab, site)
        state(tab, 'Ready')
        assert snapshot(tab)['checklist'] == saved['checklist']
        expect(tab.get_by_text('Limit reached.', exact=False)).to_be_visible()
        tab.goto(first)
        state(tab, 'Ready')
        send(tab, 'Recall')
        expect(tab.locator('article:not(.user)').last).to_contain_text('Ollama Assistant remembered')
        state(tab, 'Ready')
        used(7)
        assert tab.evaluate('document.documentElement.scrollWidth <= innerWidth')
    context.close()


if __name__ == '__main__':
    # All children, including browser tooling and fixture initialization, start
    # without the operator's provider credentials or service configuration.
    for name in list(os.environ):
        if name.startswith('AGENTFLETCH_') or name in ('OLLAMA_API_KEY', 'OPENROUTER_API_KEY'):
            del os.environ[name]
    with TemporaryDirectory() as data, TemporaryDirectory() as temp:
        private = Path(data) / 'state'
        private.mkdir(mode=0o700)
        site = Site(sys.argv[1], private)
        site.origin = ORIGIN
        site.proof = secrets.token_hex(32)
        with gateway(site, Path(temp)) as port, sync_playwright() as pw:
            browser = pw.chromium.launch(executable_path=shutil.which('chromium'),
                env={'HOME': temp, 'PATH': os.environ['PATH']},
                args=[f'--host-resolver-rules=MAP {HOST} 127.0.0.1:{port}'])
            if len(sys.argv) == 2:
                check(site, browser)
            else:
                subprocess.run(['dotnet', site.output / 'AgentFletch.Web.dll', '--init-host', site.data],
                               env=dict(os.environ, AGENTFLETCH_HOST_ORIGIN=ORIGIN, AGENTFLETCH_HOST_PROOF=site.proof),
                               cwd=site.data, check=True, timeout=15)
                fixture = Path(sys.argv[2]).resolve()
                subprocess.run(['dotnet', fixture / 'ProviderFixture.dll', '--check-allowance'], check=True, timeout=15)
                provider(site, browser, fixture)
            browser.close()
    print('PASS hosted provider allowance and tasks' if len(sys.argv) == 3 else 'PASS persistent owner host, TLS/WSS, separation, restart and pairing')
