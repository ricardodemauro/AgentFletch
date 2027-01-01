"""Own the fixed loopback port before launching. Never use an installed daemon."""
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
from pathlib import Path
import shutil
import sys
from tempfile import TemporaryDirectory
from threading import Event, Thread

from published import Site

MODEL = 'llama3.2:1b'
ROUTE = 'v1/loopback-ollama/' + MODEL
TAG = dict(name=MODEL, model=MODEL, size=1234, digest='a'*64, capabilities=['completion'],
           details=dict(format='gguf', family='llama', context_length=8192, embedding_length=2048))


class Handler(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def record(self):
        self.server.paths.append(self.path)
        if self.headers['Host'] != '127.0.0.1:11434' or any(
                h in self.headers for h in ('Cookie', 'Authorization', 'Proxy-Authorization')):
            self.server.bad = True

    def do_GET(self):
        self.record()
        if self.server.tags is None:
            self.send_response(302)
            self.send_header('Location', '/redirect')
            self.end_headers()
            return
        self.send_response(200)
        self.send_header('Content-Type', 'application/json')
        self.end_headers()
        self.wfile.write(json.dumps(dict(models=self.server.tags)).encode())

    def do_POST(self):
        self.record()
        body = json.loads(self.rfile.read(int(self.headers['Content-Length'])))
        if body['model'] != MODEL or not body['stream'] or body['max_completion_tokens'] != 1536 or 'tools' in body:
            self.server.bad = True
        if body['messages'][-1]['content'] == 'Hold':
            self.server.started.set()
            self.connection.settimeout(10)
            if not self.connection.recv(1):
                self.server.cancelled.set()
            return
        self.send_response(200)
        self.send_header('Content-Type', 'text/event-stream')
        self.end_headers()
        data = dict(id='test', model=self.server.reply, choices=[dict(index=0, finish_reason='stop',
                    delta=dict(content='Loopback greeting' if self.server.reply == MODEL else 'private-sentinel'))])
        self.wfile.write(('data: ' + json.dumps(data) + '\n\ndata: [DONE]\n\n').encode())


def api(site, server):
    with site.running(ollama='loopback'):
        call = site.request
        call('/api/session', 204, 'POST', {'code': site.code()})
        item, = json.loads(call('/api/models'))
        assert item['id'] == ROUTE and not item['configured']
        body = dict(revision=item['revision'], route=ROUTE, consent=True, action='enable')
        for patch in [dict(key='private-sentinel'), dict(route=ROUTE+'-cloud'), dict(consent=False)]:
            call('/api/ollama', 400, 'POST', {**body, **patch})
        assert not server.paths
        for tags in [None, [], [TAG, TAG], [dict(TAG, name=MODEL+'-cloud')], [dict(TAG, model=MODEL+':cloud')],
                     [dict(TAG, remote_model='private-sentinel')], [dict(TAG, remote_host='private-sentinel')],
                     [dict(TAG, upstream=True)], [dict(TAG, details={})], [dict(TAG, digest=None)]]:
            server.tags = tags
            call('/api/ollama', 422, 'POST', body)
        assert json.loads(call('/api/models')) == [item]
        server.tags = [TAG]
        call('/api/ollama', 204, 'POST', body)
        assert json.loads(call('/api/models'))[0]['configured']
        assert server.paths == ['/api/tags'] * 11
        server.paths.clear()


def browser_check(site, server):
    from playwright.sync_api import expect, sync_playwright
    from browser import button, editor, pair, state
    outside = []
    with sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path=shutil.which('chromium'))
        page = browser.new_page(ignore_https_errors=True)
        page.on('request', lambda req: outside.append(True) if not req.url.startswith(site.origin + '/') else None)
        with site.observed('private-sentinel', ollama='loopback'):
            page.goto(site.origin)
            pair(page, site)
            button(page, 'Ollama loopback · Set up').click()
            expect(page.get_by_role('dialog')).to_contain_text('Locality unverified')
            expect(page.get_by_label('Ollama API key')).not_to_be_visible()
            page.get_by_role('checkbox').check()
            with page.expect_navigation():
                button(page, 'Check tag and use for this session').click()
            page.get_by_label('Agent', exact=True).select_option('Assistant')
            page.get_by_label('Model', exact=True).select_option(ROUTE)
            button(page, 'Insert test message').click()
            assert server.paths == ['/api/tags']
            button(page, 'Send').click()
            expect(page.get_by_text('Loopback greeting', exact=True)).to_be_visible()
            state(page, 'Ready')
            link = page.url
            assert server.paths == ['/api/tags']*2 + ['/v1/chat/completions']
            for tags, expected in [([dict(TAG, digest='b'*64)], 1), ([dict(TAG, remote_host='private-sentinel')], 1),
                                   ([TAG], 2)]:
                server.tags, server.reply = tags, 'wrong:1b'
                editor(page).fill('Check')
                button(page, 'Send').click()
                expect(page.get_by_role('alert')).to_contain_text('No fallback')
                assert server.paths.count('/v1/chat/completions') == expected
                assert 'private-sentinel' not in page.content()
                button(page, '＋ New chat').click()
                page.get_by_label('Agent', exact=True).select_option('Assistant')
                page.get_by_label('Model', exact=True).select_option(ROUTE)
                state(page, 'Ready')
            editor(page).fill('Hold')
            button(page, 'Send').click()
            assert server.started.wait(5)
            button(page, 'Ollama loopback · On').click()
            with page.expect_navigation():
                button(page, 'Remove loopback from session').click()
            assert server.cancelled.wait(5)
            state(page, 'Read only')
            assert server.paths.count('/v1/chat/completions') == 3
        from owner_model import create
        server.tags, server.reply = [TAG], MODEL
        with site.running(ollama='loopback'):
            page.goto(site.origin)
            pair(page, site)
            button(page, 'Ollama loopback · Set up').click()
            page.get_by_role('checkbox').check()
            with page.expect_navigation():
                button(page, 'Check tag and use for this session').click()
            before = len(server.paths)
            create(page, site, 'Local', 'Ollama loopback · llama3.2:1b')
            assert len(server.paths) == before
            editor(page).fill('Local message')
            button(page, 'Send').click()
            expect(page.get_by_text('Loopback greeting', exact=True)).to_be_visible()
            assert server.paths[before:] == ['/api/tags', '/v1/chat/completions']
        count = len(server.paths)
        mobile = browser.new_page(ignore_https_errors=True, viewport={'width': 320, 'height': 720}, has_touch=True)
        with site.running(ollama='loopback'):
            mobile.goto(link)
            pair(mobile, site)
            state(mobile, 'Read only')
            expect(mobile.get_by_text('Loopback greeting', exact=True)).to_be_visible()
            button(mobile, 'Conversations').click()
            button(mobile, 'Ollama loopback · Set up').click()
            assert mobile.get_by_role('dialog').evaluate('e => e.scrollWidth <= e.clientWidth')
            assert len(server.paths) == count and not outside
        browser.close()


if __name__ == '__main__':
    with ThreadingHTTPServer(('127.0.0.1', 11434), Handler) as fake, TemporaryDirectory() as temp:
        fake.paths, fake.bad, fake.reply = [], False, MODEL
        fake.started, fake.cancelled = Event(), Event()
        Thread(target=fake.serve_forever, daemon=True).start()
        owner = Site(sys.argv[1], Path(temp) / 'owner')
        api(owner, fake)
        if sys.argv[2:] == ['--chromium']:
            browser_check(owner, fake)
        fake.shutdown()
        assert not fake.bad
