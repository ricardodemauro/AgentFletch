"""Paired browser against the published host with a terminal in-process Google receiver."""
from pathlib import Path
import json
import shutil
import sys
from tempfile import TemporaryDirectory
from published import Site

KEY = 'synthetic-google-secret'
FAST = 'gemini-3.5-flash-lite'
LITE = 'gemini-3.1-flash-lite'


def verify(site, fixture, browser):
    from playwright.sync_api import expect
    from browser import button, editor, pair, state
    from owner_model import create
    outside = []
    context = browser.new_context(ignore_https_errors=True)
    context.route('**/*', lambda r: r.continue_() if r.request.url.startswith(site.origin + '/')
                  else (outside.append(r.request.resource_type), r.abort()))
    tab = context.new_page()
    log = site.data / 'dispatches'

    def setup(model, replace=False):
        button(tab, 'Google Gemini · ' + ('Key set' if replace else 'Set up')).click()
        dialog = tab.get_by_role('dialog')
        expect(dialog).to_contain_text('reviewed by humans')
        assert dialog.evaluate('el => el.scrollWidth <= el.clientWidth')
        confirm = button(tab, 'Replace session key' if replace else 'Use for this session')
        expect(confirm).to_be_disabled()
        tab.get_by_label('Google model').select_option(label=model)
        tab.get_by_label('Gemini API key').fill(KEY)
        tab.get_by_role('checkbox').check()
        with tab.expect_navigation():
            confirm.click()
        expect(button(tab, 'Google Gemini · Key set')).to_be_visible()

    with site.observed(KEY, 'private-reasoning', fixture=fixture, ollama='gemini'):
        tab.goto(site.origin)
        pair(tab, site)
        setup(FAST)
        state(tab, 'Ready')
        assert not log.exists()
        tab.get_by_label('Agent', exact=True).select_option('Assistant')
        tab.get_by_label('Model', exact=True).select_option('v1/gemini/' + FAST)
        for i, prompt in enumerate(('first', 'second')):
            editor(tab).fill(prompt)
            button(tab, 'Send').click()
            expect(tab.locator('article:not(.user,.stream)')).to_have_count(i + 1)
            expect(tab.locator('article:not(.user,.stream)').last).to_contain_text('Gemini ready')
            state(tab, 'Ready')
        setup(LITE, True)
        state(tab, 'Read only')
        tab.set_viewport_size({'width': 320, 'height': 760})
        create(tab, site, 'Cedar', 'Google · ' + LITE)
        assert log.read_text().splitlines() == [FAST, FAST]
        editor(tab).fill('saved')
        button(tab, 'Send').click()
        expect(tab.locator('article:not(.user,.stream)').last).to_contain_text('Gemini ready')
        state(tab, 'Ready')
        link = tab.url
        button(tab, 'Conversations').click()
        button(tab, 'Google Gemini · Key set').click()
        assert tab.get_by_role('dialog').evaluate('el => el.scrollWidth <= el.clientWidth')
        with tab.expect_navigation():
            button(tab, 'Remove key from session').click()
        state(tab, 'Read only')
    with site.running(fixture, ollama='gemini'):
        tab.goto(link)
        pair(tab, site)
        state(tab, 'Read only')
        expect(tab.locator('article:not(.user)')).to_contain_text('Gemini ready')
        assert not outside and log.read_text().splitlines() == [FAST, FAST, LITE]
        assert KEY not in tab.content() and 'private-reasoning' not in tab.content()
    context.close()
    for file in site.data.iterdir():
        if file.is_file():
            assert KEY.encode() not in file.read_bytes() and b'private-reasoning' not in file.read_bytes()



def workspace(site, fixture, browser):
    from playwright.sync_api import expect
    from browser import button, editor, pair, state
    from owner_model import create
    outside = []
    context = browser.new_context(ignore_https_errors=True)
    context.route('**/*', lambda r: r.continue_() if r.request.url.startswith(site.origin + '/')
                  else (outside.append(r.request.resource_type), r.abort()))
    tab = context.new_page()
    log = site.data / 'dispatches'

    def settings():
        if tab.viewport_size['width'] == 320:
            button(tab, 'Conversations').click()
        button(tab, 'Settings').click()
        expect(tab.get_by_role('heading', name='Model providers')).to_be_visible()
        assert tab.locator('main').evaluate('el => el.scrollWidth <= el.clientWidth')

    with site.observed(KEY, 'synthetic-google-second', 'private-sentinel', 'fixture-ollama-secret', fixture=fixture, ollama='workspace'):
        tab.goto(site.origin)
        pair(tab, site)
        button(tab, 'Skip for now').click()
        button(tab, 'My agents').press('Enter')
        expect(tab).to_have_url(site.origin + '/agents')
        tab.reload()
        screen = tab.get_by_role('dialog')
        expect(screen).to_contain_text('No eligible session model')
        screen.locator('.entry').filter(has_text='Meeting notes').press('Enter')
        expect(tab.get_by_label('Name', exact=True)).to_be_focused()
        expect(tab.get_by_label('Instructions', exact=True)).to_have_value('Turn the supplied notes into decisions, actions and open questions. Preserve stated owners and deadlines. Mark missing details as unknown.')
        expect(tab.get_by_label('Agent model')).to_have_count(0)
        screen.locator('summary').press('Enter')
        expect(screen).to_contain_text('No external model calls')
        button(tab, 'Discard draft').click()
        button(tab, 'Close').click()
        expect(tab).to_have_url(site.origin + '/')
        assert not tab.request.get(site.origin + '/api/definitions').json()['agents']
        tab.get_by_label('Agent', exact=True).select_option('Echo')
        editor(tab).fill('offline draft')
        settings()
        button(tab, 'Back to chat').click()
        expect(editor(tab)).to_have_value('offline draft')
        expect(tab.get_by_label('Agent', exact=True)).to_have_value('Echo')
        settings()
        tab.go_back()
        expect(editor(tab)).to_have_value('offline draft')
        button(tab, 'My agents').click()
        expect(screen).to_contain_text('No saved agents')
        second = context.new_page()
        second.goto(site.origin)
        button(second, 'Sign out').click()
        expect(tab.get_by_label('Pairing code')).to_be_visible()
        second.close()
        pair(tab, site)
        expect(screen).to_contain_text('No saved agents')
        button(tab, 'Close').click()
        state(tab, 'Ready')
        expect(editor(tab)).to_have_value('')
        expect(tab.get_by_label('Agent', exact=True)).to_have_value('Outline')
        settings()
        button(tab, 'Workspaces').press('Enter')
        expect(tab.locator('main')).to_contain_text('No folders offered')
        tab.set_viewport_size({'width': 320, 'height': 720})
        tab.locator('af-access-settings summary').press('Enter')
        expect(tab.get_by_text('./start-demo --prepare-reader', exact=True)).to_be_visible()
        assert tab.locator('main').evaluate('el => el.scrollWidth <= el.clientWidth')
        tab.set_viewport_size({'width': 1280, 'height': 850})
        button(tab, 'Skills').click()
        expect(tab.locator('main')).to_contain_text('No recipes offered')
        button(tab, 'Manage agents').click()
        expect(screen).to_contain_text('No saved agents')
        button(tab, 'Close').click()
        expect(tab).to_have_url(site.origin + '/settings/skills')
        button(tab, 'System').click()
        tab.reload()
        expect(tab.locator('main')).to_contain_text('Local SQLite')
        expect(tab.locator('main')).to_contain_text('Operational console logs enabled · Local metrics and traces enabled')
        assert str(site.data) not in tab.locator('main').inner_text()
        button(tab, 'Providers').click()
        assert not log.exists()
        button(tab, 'Ollama Cloud · Set up').click()
        tab.get_by_label('Ollama API key', exact=True).fill('invalid')
        dialog = tab.get_by_role('dialog')
        dialog.get_by_role('checkbox').check()
        button(dialog, 'Use for this session').click()
        expect(dialog).to_contain_text('Check the API key format')
        tab.get_by_label('Ollama API key', exact=True).fill('fixture-ollama-secret')
        dialog.get_by_role('checkbox').check()
        with tab.expect_navigation():
            button(dialog, 'Use for this session').click()
        expect(button(tab, 'Ollama Cloud · Key set')).to_be_visible()
        for model, status in [(FAST, 'Set up'), (LITE, 'Key set')]:
            button(tab, 'Google Gemini · ' + status).click()
            dialog.get_by_label('Google model').select_option(label=model)
            dialog.get_by_label('Gemini API key').fill(KEY)
            dialog.get_by_role('checkbox').check()
            with tab.expect_navigation():
                button(dialog, 'Use for this session' if status == 'Set up' else 'Replace session key').click()
            expect(button(tab, 'Google Gemini · Key set')).to_be_visible()
        expect(button(tab, 'Ollama Cloud · Set up')).to_be_visible()
        button(tab, 'Prepare test chat…').click()
        expect(editor(tab)).to_have_value('Reply with a short greeting.')
        assert not log.exists()
        button(tab, 'Send').click()
        expect(tab.locator('article:not(.user,.stream)')).to_contain_text('Gemini ready')
        state(tab, 'Ready')
        first = tab.url
        tab.set_viewport_size({'width': 320, 'height': 760})
        settings()
        metadata = site.data / 'dispatches.metadata'
        assert not metadata.exists()
        before = tab.request.get(site.origin + '/api/models').json()
        button(tab, 'Google Gemini · Key set').click()
        dialog.get_by_label('Google model').select_option(label=LITE)
        field = dialog.get_by_label('Gemini API key')
        field.fill(KEY)
        test = button(dialog, 'Test model visibility')
        delayed = []

        def hold(route):
            response = route.fetch()
            assert response.json() == {'visible': True}
            delayed.append((route, response))

        # Hold a real host result for draft A until the owner has changed the field to B.
        tab.route('**/api/provider', hold, times=1)
        test.click()
        expect(test).to_be_disabled()
        field.fill('synthetic-google-second')
        route, response = delayed.pop()
        route.fulfill(response=response)
        expect(test).to_be_enabled()
        expect(dialog.get_by_role('status')).to_have_text('')
        expect(dialog.get_by_role('checkbox')).not_to_be_checked()
        assert metadata.read_text().splitlines() == [LITE]
        test.click()
        expect(dialog.get_by_role('status')).to_contain_text('Model metadata visible')
        expect(dialog).not_to_contain_text('private-sentinel')
        dialog.get_by_label('Google model').select_option(label=FAST)
        expect(dialog.get_by_role('status')).to_have_text('')
        button(dialog, 'Close').click()
        assert metadata.read_text().splitlines() == [LITE, LITE]
        assert tab.request.get(site.origin + '/api/models').json() == before
        tab.goto(first)
        state(tab, 'Ready')
        expect(tab.locator('article:not(.user,.stream)')).to_contain_text('Gemini ready')
        assert log.read_text().splitlines() == [LITE]
        create(tab, site, 'Cedar', 'Google · ' + LITE)
        editor(tab).fill('saved')
        button(tab, 'Send').click()
        expect(tab.locator('article:not(.user,.stream)')).to_contain_text('Gemini ready')
        state(tab, 'Ready')
        saved = tab.url
        button(tab, 'Conversations').click()
        button(tab, 'Schedules').press('Enter')
        button(tab, '＋ New schedule').click()
        tab.get_by_label('Title', exact=True).fill('Monday checklist')
        tab.get_by_label('Assigned agent').select_option('Outline')
        tab.get_by_label('Instructions').fill('Prepare the local checklist.')
        button(tab, 'Preview times').click()
        expect(tab.locator('.times div')).to_have_count(5)
        button(tab, 'Save draft').click()
        expect(tab.get_by_text('Paused · Revision 1')).to_be_visible()
        draft = tab.url
        assert log.read_text().splitlines() == [LITE, LITE]
    with site.running(fixture, ollama='workspace'):
        tab.goto(saved)
        pair(tab, site)
        state(tab, 'Read only')
        tab.goto(draft)
        expect(tab.get_by_text('Paused · Revision 1')).to_be_visible()
        expect(tab.get_by_label('Title', exact=True)).to_have_value('Monday checklist')
        expect(tab.get_by_label('History filter')).to_be_visible()
        button(tab, 'Find runs').click()
        expect(tab.get_by_text('No admitted runs found.')).to_be_visible()
        tab.goto(saved)
        state(tab, 'Read only')
        settings()
        expect(tab.locator('main')).to_contain_text('Last choice only')
        expect(tab.locator('main')).to_contain_text('Gemini 3.1')
        button(tab, 'Google Gemini · Set up').click()
        dialog.get_by_label('Google model').select_option(label=LITE)
        dialog.get_by_label('Gemini API key').fill(KEY)
        dialog.get_by_role('checkbox').check()
        with tab.expect_navigation():
            button(dialog, 'Use for this session').click()
        button(tab, 'Google Gemini · Key set').click()
        with tab.expect_navigation():
            button(dialog, 'Remove key from session').click()
        expect(tab.locator('main')).to_contain_text('No provider connected')
        tab.goto(first)
        state(tab, 'Read only')
        assert not outside and log.read_text().splitlines() == [LITE, LITE]
    context.close()


def api(site, fixture, mode='gemini'):
    endpoint = '/api/provider' if mode == 'workspace' else '/api/gemini'
    with site.running(fixture, ollama=mode):
        call = site.request
        call(endpoint, 401, 'POST', {})
        call('/api/system', 401)
        call('/api/session', 204, 'POST', {'code': site.code()})
        assert json.loads(call('/api/system')) == {'container': False, 'logs': False, 'telemetry': False}
        revision = json.loads(call('/api/models'))[0]['revision']
        body = dict(action='enable', key=KEY, route='v1/gemini/' + FAST, consent=True, revision=revision)
        for change in [dict(route='other'), dict(endpoint='fake'), dict(consent=False)]:
            call(endpoint, 400, 'POST', {**body, **change})
        call(endpoint, 403, 'POST', body, xsrf=False)
        call(endpoint, 403, 'POST', body, origin=False)
        probe = dict(body, action='inspectGoogle')
        evidence = site.data / 'dispatches.metadata'
        for change in [dict(route='v1/session-ollama/gpt-oss:120b'), dict(consent=False),
                       dict(route='v1/loopback-ollama/llama3.2:1b'), dict(endpoint='other'), dict(prompt='hidden')]:
            call(endpoint, 400, 'POST', dict(probe, **change))
        call(endpoint, 403, 'POST', probe, xsrf=False)
        call(endpoint, 403, 'POST', probe, origin=False)
        assert not evidence.exists()
        for error in ['denied', 'offline', 'redirect', 'wrong', 'oversized', 'unknown']:
            call(endpoint, 422, 'POST', dict(probe, key='synthetic-google-' + error))
        assert json.loads(call(endpoint, 200, 'POST', probe)) == {'visible': True}
        unchanged, = json.loads(call('/api/models'))
        assert unchanged['revision'] == revision and not unchanged['configured']
        call(endpoint, 204, 'POST', body)
        call(endpoint, 409, 'POST', probe)
        assert evidence.read_text().splitlines() == [FAST] * 7
        call(endpoint, 409, 'POST', body)
        active, = json.loads(call('/api/models'))
        assert active['model'] == FAST
        if mode == 'workspace':
            assert (site.data / 'preferred-model').read_text() == body['route']
            cloud = 'v1/session-ollama/gpt-oss:120b'
            call('/api/threads', 409, 'POST', dict(agentId='Assistant', modelId=cloud, providerRevision=active['revision']))
            call(endpoint, 204, 'POST', dict(body, key='fixture-ollama-secret', route=cloud, revision=active['revision']))
            switched, = json.loads(call('/api/models'))
            assert switched['id'] == cloud and switched['revision'] != active['revision']
            call('/api/threads', 409, 'POST', dict(agentId='Assistant', modelId=body['route'], providerRevision=active['revision']))
            assert (site.data / 'preferred-model').read_text() == cloud
        call('/api/session', 204, 'DELETE')
        call(endpoint, 401, 'POST', body)
        assert not (site.data / 'dispatches').exists()


if __name__ == '__main__':
    with TemporaryDirectory() as folder:
        site = Site(Path(sys.argv[1]).resolve(), Path(folder) / 'google')
        fixture = Path(sys.argv[2]).resolve()
        api(site, fixture)
        api(Site(Path(sys.argv[1]).resolve(), Path(folder) / "settings-api"), fixture, "workspace")
        print('Gemini paired settings and negative checks passed.')
        if '--chromium' in sys.argv:
            from playwright.sync_api import sync_playwright
            with sync_playwright() as pw:
                client = pw.chromium.launch(executable_path=shutil.which('chromium'))
                verify(site, fixture, client)
                workspace(Site(Path(sys.argv[1]).resolve(), Path(folder) / "settings"), fixture, client)
                client.close()
            print('Google session, streaming, saved agent and retired history passed.')
