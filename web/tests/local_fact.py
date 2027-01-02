"""Optional published Linux journey. One owner-carried line, two independent grants."""
from http.server import ThreadingHTTPServer
import json
import os
from pathlib import Path
import shutil
import sqlite3
import subprocess
import sys
from tempfile import TemporaryDirectory
from threading import Event, Thread

from playwright.sync_api import expect, sync_playwright

from browser import button, editor, pair, state
from demo import launch, prepare_reader, trust_demo
from loopback import Handler, MODEL, ROUTE, TAG, choose
from owner_model import select_saved_model
from published import Site

CHAT = '/v1/chat/completions'
CITED = 'Tuesday (README.md, line 1).'


class Receiver(Handler):
    def do_GET(self):
        if self.path != '/api/tags':
            self.server.bad = True
        if self.server.pause:
            self.server.checking.set()
            if not self.server.release.wait(15):
                self.server.bad = True
        try:
            super().do_GET()  # Always offer a valid digest, even after revocation.
        except (BrokenPipeError, ConnectionResetError):
            if not self.server.release.is_set():
                raise

    def do_POST(self):
        self.record()
        body = json.loads(self.rfile.read(int(self.headers['Content-Length'])))
        messages = body['messages']
        prefix = 'Verifier guide\n\nExecuting agent (identity data only): '
        if (self.path != CHAT or set(body) != {'messages', 'model', 'stream', 'max_completion_tokens'}
                or body['model'] != MODEL or not body['stream'] or body['max_completion_tokens'] != 1536
                or 'reader-only-sentinel' in json.dumps(body)
                or len(messages) != 2 or messages[0]['role'] != 'system'
                or not messages[0]['content'].startswith(prefix)
                or json.loads(messages[0]['content'][len(prefix):])['name'] != 'Verifier'
                or messages[1] != dict(role='user', content='README.md line 1: The demo opens on Tuesday. Which day? Cite the line.')):
            self.server.bad = True
            self.send_error(400)
            return
        self.reply(CITED)


def exercise(site, env, server, browser):
    context = browser.new_context()
    outside = []
    context.route('**/*', lambda r: r.continue_() if r.request.url.startswith(site.origin + '/')
                  else (outside.append(True), r.abort()))
    context.on('page', lambda p: p.on('websocket', lambda w: outside.append(True)
               if not w.url.startswith('wss://localhost:7246/') else None))
    page = context.new_page()
    reader = site.data
    revision, source = prepare_reader(site, env)
    source.write_text('The demo opens on Tuesday.\nreader-only-sentinel\n')
    with launch(site, env, '--reader', revision):
        page.goto(site.origin)
        pair(page, site)
        state(page, 'Ready')
        button(page, 'My agents').click()
        button(page, 'Create agent').click()
        page.get_by_label('Name', exact=True).fill('Source')
        page.get_by_label('Instructions', exact=True).fill('Read the demo note')
        page.get_by_label('Read files in manual').check()
        button(page, 'Review permissions').click()
        expect(page.get_by_role('dialog')).to_contain_text('Read files in manual')
        button(page, 'Approve and save').click()
        expect(page.get_by_role('dialog')).to_contain_text('Saved.')
        button(page, 'Close').click()
        button(page, '＋ New chat').click()
        agent = page.get_by_label('Agent', exact=True)
        agent.select_option(label=agent.locator('option').filter(has_text='Source').inner_text())
        button(page, 'Insert read example').click()
        button(page, 'Send').click()
        preview = page.locator('article.reply')
        expect(preview).to_contain_text('reader-only-sentinel')
        state(page, 'Ready')
        read_link = page.url
        line = next(s for s in preview.inner_text().splitlines() if s.startswith('1. '))
        assert line == '1. The demo opens on Tuesday.' and not server.paths
        button(page, 'Sign out').click()
        expect(page.get_by_label('Pairing code')).to_be_visible()

    site.data = reader.parent / '.agentfletch-loopback'
    with launch(site, env, '--loopback'):
        page.goto(site.origin)
        pair(page, site)
        state(page, 'Ready')
        button(page, 'Ollama loopback · Set up').click()
        choose(page, ROUTE, TAG)
        select_saved_model(page, 'Verifier', 'Ollama loopback · llama3.2:1b')
        editor(page).fill('README.md line 1: ' + line[3:] + ' Which day? Cite the line.')
        assert server.paths == ['/api/tags']*2
        button(page, 'Send').click()
        expect(page.locator('article.reply')).to_contain_text(CITED)
        state(page, 'Ready')
        model_link = page.url
        assert 'reader-only-sentinel' not in page.content()
        assert model_link != read_link and server.paths == ['/api/tags']*3 + [CHAT]

        # Stop after the next digest recheck starts, before handing off chat data.
        peer = context.new_page()
        peer.goto(site.origin)
        button(peer, 'Ollama loopback · On').click()
        server.pause = True
        try:
            editor(page).fill('Must never leave')
            button(page, 'Send').click()
            assert server.checking.wait(5)
            with peer.expect_navigation():
                button(peer, 'Remove loopback from session').click()
        finally:
            server.release.set()
        state(page, 'Read only')
        peer.close()
    page.set_viewport_size({'width': 320, 'height': 720})
    with launch(site, env, '--loopback'):
        page.goto(model_link)
        pair(page, site)
        state(page, 'Read only')
        expect(page.locator('article.reply')).to_contain_text(CITED)
    with sqlite3.connect(site.data / 'agentfletch.db') as db:
        assert db.execute('select count(*) from ToolInvocations').fetchone() == (0,)
        assert db.execute('select count(*) from Runs').fetchone() == (2,)
    site.data = reader
    with launch(site, env, '--reader', revision):
        page.goto(read_link)
        pair(page, site)
        state(page, 'Read only')
        expect(page.locator('article.reply')).to_contain_text('reader-only-sentinel')
    context.close()
    assert not outside and not server.bad and server.paths == ['/api/tags']*3 + [CHAT, '/api/tags']
    with sqlite3.connect(reader / 'agentfletch.db') as db:
        assert db.execute('select Name, Status from ToolInvocations').fetchall() == [('read_file', 3)]
        assert db.execute('select count(*) from Runs').fetchone() == (1,)


if __name__ == '__main__':
    # Fail before startup if anything else (including a real daemon) owns this port.
    with ThreadingHTTPServer(('127.0.0.1', 11434), Receiver) as fake, TemporaryDirectory() as tmp:
        fake.paths, fake.bad, fake.tags = [], False, [TAG]
        fake.selected = fake.reply = MODEL
        fake.pause, fake.checking, fake.release = False, Event(), Event()
        Thread(target=fake.serve_forever, daemon=True).start()
        home = Path(tmp)
        env = dict(PATH=os.environ['PATH'], HOME=tmp, DOTNET_CLI_TELEMETRY_OPTOUT='1',
                   DOTNET_GENERATE_ASPNET_CERTIFICATE='false', DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE='true')
        site = Site(sys.argv[1], home / 'AgentFletch-Reader')
        site.port, site.origin = 7246, 'https://localhost:7246'
        subprocess.run(['dotnet', 'dev-certs', 'https', '-ep', home / 'demo.pem', '--format', 'PEM'],
                       cwd=home, env=env, stdout=subprocess.DEVNULL, check=True)
        trust_demo(home, env)
        with sync_playwright() as pw:
            browser = pw.chromium.launch(executable_path=shutil.which('chromium'), env=env)
            exercise(site, env, fake, browser)
            browser.close()
        fake.shutdown()
