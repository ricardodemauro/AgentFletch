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


def api(site, fixture):
    with site.running(fixture, ollama='gemini'):
        call = site.request
        call('/api/gemini', 401, 'POST', {})
        call('/api/session', 204, 'POST', {'code': site.code()})
        revision = json.loads(call('/api/models'))[0]['revision']
        body = dict(action='enable', key=KEY, route='v1/gemini/' + FAST, consent=True, revision=revision)
        for change in [dict(route='other'), dict(endpoint='fake'), dict(consent=False)]:
            call('/api/gemini', 400, 'POST', {**body, **change})
        call('/api/gemini', 403, 'POST', body, xsrf=False)
        call('/api/gemini', 403, 'POST', body, origin=False)
        call('/api/gemini', 204, 'POST', body)
        call('/api/gemini', 409, 'POST', body)
        assert json.loads(call('/api/models'))[0]['model'] == FAST
        call('/api/session', 204, 'DELETE')
        call('/api/gemini', 401, 'POST', body)
        assert not (site.data / 'dispatches').exists()


if __name__ == '__main__':
    with TemporaryDirectory() as folder:
        site = Site(Path(sys.argv[1]).resolve(), Path(folder) / 'google')
        fixture = Path(sys.argv[2]).resolve()
        api(site, fixture)
        print('Gemini paired settings and negative checks passed.')
        if '--chromium' in sys.argv:
            from playwright.sync_api import sync_playwright
            with sync_playwright() as pw:
                client = pw.chromium.launch(executable_path=shutil.which('chromium'))
                verify(site, fixture, client)
                client.close()
            print('Google session, streaming, saved agent and retired history passed.')
