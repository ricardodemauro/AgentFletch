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


LARGER = 'llama3.2:3b'
SECOND = dict(TAG, name=LARGER, model=LARGER, digest='c'*64)
OTHER = 'v1/loopback-ollama/' + LARGER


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
        if body['model'] != self.server.selected or not body['stream'] or body['max_completion_tokens'] != 1536 or 'tools' in body:
            self.server.bad = True
        if body['messages'][-1]['content'] == 'Hold':
            self.server.started.set()
            self.connection.settimeout(10)
            if not self.connection.recv(1):
                self.server.cancelled.set()
            return
        self.reply('Loopback greeting')

    def reply(self, answer):
        self.send_response(200)
        self.send_header('Content-Type', 'text/event-stream')
        self.end_headers()
        data = dict(id='test', model=self.server.reply, choices=[dict(index=0, finish_reason='stop',
                    delta=dict(content=answer if self.server.reply == self.server.selected else 'private-sentinel'))])
        self.wfile.write(('data: ' + json.dumps(data) + '\n\ndata: [DONE]\n\n').encode())


def api(site, server, mode='loopback'):
    endpoint = '/api/provider' if mode == 'workspace' else '/api/ollama'
    with site.running(ollama=mode):
        call = site.request
        call('/api/session', 204, 'POST', {'code': site.code()})
        item, = json.loads(call('/api/models'))
        assert not item['configured']
        if mode == 'workspace':
            assert item['workspace']['allowLocal'] and not item['workspace']['preferred']
        else:
            assert item['id'] == ROUTE
        inspect = dict(revision=item['revision'], action='inspect')
        call(endpoint, 403, 'POST', inspect, origin=False)
        call(endpoint, 403, 'POST', inspect, xsrf=False)
        body = dict(revision=item['revision'], route=ROUTE, digest=TAG['digest'], consent=True, action='enable')
        for patch in [dict(key='private-sentinel'), dict(route=ROUTE+'-cloud'), dict(consent=False),
                      dict(digest='A'*64), dict(digest=None), dict(route=OTHER+'/../')]:
            call(endpoint, 400, 'POST', {**body, **patch})
        assert not server.paths
        for tags in [None, [], [dict(TAG, name=MODEL.upper())], [TAG, dict(TAG, name='library/'+MODEL)],
                     [dict(SECOND, remote_host='private-sentinel')], [dict(TAG, details=dict(TAG['details'], parent_model='cloud'))],
                     [TAG, TAG], [dict(TAG, name=MODEL+'-cloud')], [dict(TAG, model=MODEL+':cloud')],
                     [dict(TAG, remote_model='private-sentinel')], [dict(TAG, remote_host='private-sentinel')],
                     [dict(TAG, upstream=True)], [dict(TAG, details={})], [dict(TAG, digest=None)]]:
            server.tags = tags
            call(endpoint, 422, 'POST', inspect)
        assert json.loads(call('/api/models')) == [item]
        server.tags = [TAG, SECOND, dict(TAG, name='private-sentinel', model='private-sentinel')]
        assert json.loads(call(endpoint, 200, 'POST', inspect)) == [
            dict(route=ROUTE, model=MODEL, digest=TAG['digest']), dict(route=OTHER, model=LARGER, digest=SECOND['digest'])]
        call(endpoint, 422, 'POST', dict(body, digest=SECOND['digest']))
        call(endpoint, 204, 'POST', body)
        active, = json.loads(call('/api/models'))
        assert active['configured'] and active['id'] == ROUTE
        call(endpoint, 422, 'POST', dict(body, revision=active['revision'], route=OTHER))
        assert json.loads(call('/api/models')) == [active]
        call(endpoint, 204, 'POST', dict(body, revision=active['revision'], route=OTHER, digest=SECOND['digest']))
        new, = json.loads(call('/api/models'))
        assert new['configured'] and new['id'] == OTHER and new['revision'] != active['revision']
        assert json.loads(call('/api/definitions'))['provider'] is None
        count = len(server.paths)
        call(endpoint, 409, 'POST', body)
        call('/api/threads', 409, 'POST', dict(agentId='Editor', modelId=ROUTE, providerRevision=new['revision']))
        call('/api/session', 204, 'DELETE')
        call(endpoint, 401, 'POST', inspect)
        call('/api/session', 204, 'POST', {'code': site.code()})
        call(endpoint, 409, 'POST', dict(body, revision=new['revision']))
        assert len(server.paths) == count and set(server.paths) == {'/api/tags'}
        server.paths.clear()


def choose(tab, route, tag):
    from browser import button
    from playwright.sync_api import expect
    dialog = tab.get_by_role('dialog')
    approve = button(tab, 'Use selected model')
    expect(approve).to_be_disabled()
    button(tab, 'Check installed models').click()
    selection = tab.get_by_role('combobox', name='Installed model', exact=True)
    expect(selection).to_have_value('')
    selection.select_option(route)
    expect(dialog).to_contain_text(tag['digest'])
    assert dialog.evaluate('e => e.scrollWidth <= e.clientWidth')
    tab.get_by_role('checkbox').check()
    with tab.expect_navigation():
        approve.click()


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
            choose(page, ROUTE, TAG)
            page.get_by_label('Agent', exact=True).select_option('Assistant')
            page.get_by_label('Model', exact=True).select_option(ROUTE)
            button(page, 'Insert test message').click()
            assert server.paths == ['/api/tags']*2
            button(page, 'Send').click()
            expect(page.get_by_text('Loopback greeting', exact=True)).to_be_visible()
            state(page, 'Ready')
            link = page.url
            assert server.paths == ['/api/tags']*3 + ['/v1/chat/completions']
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
            choose(page, ROUTE, TAG)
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
            server.tags, server.reply, server.selected = [TAG, SECOND], LARGER, LARGER
            choose(mobile, OTHER, SECOND)
            state(mobile, 'Read only')
            button(mobile, 'Conversations').click()
            button(mobile, '＋ New chat').click()
            mobile.get_by_label('Agent', exact=True).select_option('Editor')
            mobile.get_by_label('Model', exact=True).select_option(OTHER)
            editor(mobile).fill('Edit a greeting')
            button(mobile, 'Send').click()
            expect(mobile.get_by_text('Loopback greeting', exact=True)).to_be_visible()
            state(mobile, 'Ready')
            assert server.paths[count:] == ['/api/tags']*3 + ['/v1/chat/completions']
            button(mobile, 'Conversations').click()
            button(mobile, 'Ollama loopback · On').click()
            choose(mobile, ROUTE, TAG)
            state(mobile, 'Read only')
            expect(mobile.get_by_text('Loopback greeting', exact=True)).to_be_visible()
            assert server.paths[count+4:] == ['/api/tags']*2
            larger_chat = mobile.url
        with site.running(ollama='loopback'):
            mobile.goto(larger_chat)
            pair(mobile, site)
            state(mobile, 'Read only')
            expect(mobile.get_by_text('Loopback greeting', exact=True)).to_be_visible()
            expect(mobile.locator('header')).to_contain_text('3B')
            assert len(server.paths) == count + 6
        browser.close()


if __name__ == '__main__':
    with ThreadingHTTPServer(('127.0.0.1', 11434), Handler) as fake, TemporaryDirectory() as temp:
        fake.paths, fake.bad, fake.reply = [], False, MODEL
        fake.selected = MODEL
        fake.started, fake.cancelled = Event(), Event()
        Thread(target=fake.serve_forever, daemon=True).start()
        owner = Site(sys.argv[1], Path(temp) / 'owner')
        api(owner, fake)
        if sys.argv[2:] == ['--chromium']:
            browser_check(owner, fake)
        fake.paths.clear()
        api(Site(sys.argv[1], Path(temp) / 'workspace'), fake, 'workspace')
        fake.shutdown()
        assert not fake.bad
