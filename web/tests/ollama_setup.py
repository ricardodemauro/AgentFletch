"""Private synthetic settings, using the ordinary published host and an offline terminal handler."""
import json
from pathlib import Path
import shutil
import sys
from tempfile import TemporaryDirectory
import time

from published import Site

ROUTE = 'v1/session-ollama/gpt-oss:120b'
SECRET = 'fixture-ollama-secret'


def api(site):
    with site.running(ollama=True):
        call = site.request
        call('/api/ollama', 401, 'POST', {})
        call('/api/session', 204, 'POST', {'code': site.code()})

        def option():
            model, = json.loads(call('/api/models'))
            assert model['id'] == ROUTE and set(model) == {'id', 'provider', 'model', 'label', 'configured', 'revision'}
            return model

        old = option()
        assert not old['configured']
        body = dict(action='enable', key=SECRET, consent=True, route=ROUTE, revision=old['revision'])
        def change(data, status, **flags):
            call('/api/ollama', status, 'POST', data, **flags)

        change(body, 403, origin=False)
        change(body, 403, xsrf=False)
        for bad in [dict(consent=False), dict(route='v1/ollama/gpt-oss:120b'), dict(key='invalid\nkey'),
                    dict(endpoint='https://example.invalid'), dict(key=None)]:
            change({**body, **bad}, 400)
        assert option() == old
        definitions = '/api/definitions'
        assert json.loads(call(definitions))['provider'] is None
        change(body, 204)
        choice = json.loads(call(definitions))['provider']
        review = definitions + '/review'
        proposal = dict(profileId=choice['profileId'], generation=choice['generation'], name='Test', instructions='Help')
        call(review, 403, 'POST', proposal, xsrf=False)
        call(review, 403, 'POST', proposal, origin=False)
        for extra in [dict(skill='test-plan-v1', alias='manual'), dict(modelId='remote'), dict(profileId='other')]:
            call(review, 400, 'POST', {**proposal, **extra})
        def reviewed():
            ticket = json.loads(call(review, 200, 'POST', proposal))['ticket']
            return dict(proposal, ticket=ticket)
        commit = reviewed()
        call(definitions, 409, 'POST', dict(commit, instructions='Changed'))
        saved = json.loads(call(definitions, 200, 'POST', commit))
        call(definitions, 409, 'POST', commit)
        old_ticket = reviewed()
        active = option()
        assert active['configured'] and active['revision'] != old['revision']
        change(body, 409)
        body.update(revision=active['revision'])
        change(dict(body, key='bad key'), 400)
        def interrupt():
            raise InterruptedError()
        try:
            change(body, 204, before_body=interrupt)
            raise AssertionError('Upload was not interrupted')
        except InterruptedError:
            pass
        assert option() == active
        request = dict(agentId='Assistant', modelId=ROUTE)
        call('/api/threads', 409, 'POST', request)
        call('/api/threads', 409, 'POST', dict(request, providerRevision=old['revision']))
        call('/api/threads', 400, 'POST', dict(request, modelId='v1/ollama/gpt-oss:120b'))
        thread = json.loads(call('/api/threads', 200, 'POST', dict(request, providerRevision=active['revision'])))
        # A fully authorized upload is still fenced if sign-out wins before body completion.
        change(body, 401, before_body=lambda: call('/api/session', 204, 'DELETE'))
        call('/api/session', 204, 'POST', {'code': site.code()})
        assert not option()['configured']
        call(definitions, 409, 'POST', old_ticket)
        change(dict(body, revision=option()['revision']), 204)
        call(definitions, 409, 'POST', old_ticket)
        call('/api/threads', 409, 'POST', dict(agentId=saved['binding']))
        assert json.loads(call('/api/threads'))[0]['archived']
        call('/ws/' + thread['id'], 404, upgrade=True)
    with site.running(ollama=True):
        call('/api/session', 204, 'POST', {'code': site.code()})
        assert not option()['configured']
        assert json.loads(call('/api/threads'))[0]['archived']
    for file in site.data.iterdir():
        if file.is_file():
            assert SECRET.encode() not in file.read_bytes()


def browser_check(site, fixture):
    from playwright.sync_api import expect, sync_playwright
    from browser import button, editor, pair, state

    def dispatches():
        path = site.data / 'dispatches'
        return path.read_text().splitlines() if path.exists() else []

    def open_settings(page, enabled):
        button(page, 'Ollama Cloud · ' + ('Key set' if enabled else 'Set up')).click()
        expect(page.get_by_role('dialog')).to_contain_text('usage metadata')
        # Hosted CSP rejects inline component styles. Verify the published stylesheet took effect.
        expect(page.get_by_role('dialog')).to_have_css('border-radius', '14px')

    def save(page, enabled, secret):
        page.get_by_label('Ollama API key').fill(secret)
        page.get_by_role('checkbox').check()
        button(page, 'Replace session key' if enabled else 'Use for this session').click()

    outside, wire = [], []
    with sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path=shutil.which('chromium'))
        context = browser.new_context(ignore_https_errors=True)
        context.on('request', lambda r: outside.append(True) if not r.url.startswith(site.origin + '/') else None)
        tab = context.new_page()
        peer = context.new_page()
        for page in (tab, peer):
            page.on('websocket', lambda ws: ws.on('framereceived', lambda frame: wire.append(str(frame))))
        with site.observed(SECRET, 'private-reasoning', fixture=fixture, ollama=True):
            tab.goto(site.origin)
            pair(tab, site)
            state(tab, 'Ready')
            tab.get_by_label('Agent', exact=True).select_option('Assistant')
            expect(tab.locator('.agent-details summary')).to_contain_text('Session setup required')
            open_settings(tab, False)
            save(tab, False, SECRET)
            expect(button(tab, 'Ollama Cloud · Key set')).to_be_visible()
            tab.get_by_label('Agent', exact=True).select_option('Assistant')
            tab.get_by_label('Model', exact=True).select_option(ROUTE)
            expect(tab.locator('.agent-details summary')).to_contain_text('Session configured · Ollama · GPT-OSS 120B')
            button(tab, 'Insert test message').click()
            assert not dispatches()
            button(tab, 'Send').click()
            expect(tab.get_by_text('Ollama Assistant ready', exact=True)).to_be_visible()
            link = tab.url
            state(tab, 'Ready')
            peer.goto(site.origin)
            open_settings(peer, True)
            save(peer, True, 'bad key')
            expect(peer.get_by_role('dialog')).to_contain_text('unchanged')
            expect(peer.get_by_label('Ollama API key')).to_have_value('')
            editor(tab).fill('Hold')
            button(tab, 'Send').click()
            for _ in range(100):
                if len(dispatches()) == 2:
                    break
                time.sleep(.05)
            assert dispatches() == ['Ollama'] * 2
            with peer.expect_navigation():
                save(peer, True, SECRET)
            state(tab, 'Disconnected')
            for _ in range(100):
                if (site.data / 'dispatches.cancelled').exists():
                    break
                time.sleep(.05)
            assert (site.data / 'dispatches.cancelled').exists()
            tab.reload()
            state(tab, 'Read only')
            expect(tab.get_by_text('Ollama Assistant ready', exact=True)).to_be_visible()
            expect(button(tab, 'Send')).to_have_count(0)
            peer.get_by_label('Agent', exact=True).select_option('Editor')
            peer.get_by_label('Model', exact=True).select_option(ROUTE)
            editor(peer).fill('Denied')
            button(peer, 'Send').click()
            expect(peer.get_by_role('alert')).to_contain_text('No fallback')
            open_settings(tab, True)
            button(tab, 'Remove key from session').click()
            expect(button(tab, 'Ollama Cloud · Set up')).to_be_visible()
            state(peer, 'Disconnected')
            for path in ('models', 'threads', 'agents', 'agents/details'):
                wire.append(tab.request.get(site.origin + '/api/' + path).text())
            assert SECRET not in ''.join(wire) + tab.content() + peer.content()
            assert dispatches() == ['Ollama'] * 3
        context.close()
        mobile = browser.new_page(ignore_https_errors=True, viewport={'width': 320, 'height': 720}, has_touch=True)
        mobile.on('request', lambda r: outside.append(True) if not r.url.startswith(site.origin + '/') else None)
        with site.running(fixture, ollama=True):
            mobile.goto(link)
            pair(mobile, site)
            state(mobile, 'Read only')
            button(mobile, 'Conversations').click()
            open_settings(mobile, False)
            assert mobile.get_by_role('dialog').evaluate('e => e.scrollWidth <= e.clientWidth')
            with mobile.expect_navigation():
                save(mobile, False, SECRET)
            state(mobile, 'Read only')
            expect(mobile.get_by_text('Ollama Assistant ready', exact=True)).to_be_visible()
            assert dispatches() == ['Ollama'] * 3
        browser.close()
        assert not outside
    for file in site.data.iterdir():
        if file.is_file():
            assert SECRET.encode() not in file.read_bytes()


if __name__ == '__main__':
    with TemporaryDirectory() as temp:
        site = Site(sys.argv[1], Path(temp) / 'owner')
        if len(sys.argv) == 2:
            api(site)
        else:
            browser_check(site, Path(sys.argv[2]).resolve())
    print('Session Ollama setup passed.')
