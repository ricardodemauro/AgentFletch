"""Disposable published local task panel. No model credentials or external data."""
import json
import sys
import time
from tempfile import TemporaryDirectory



def api(site):
    call = site.request
    definitions = '/api/definitions'
    review = definitions + '/review'
    threads = '/api/threads'
    with site.running(link=True):
        call('/api/session', 204, 'POST', {'code': site.code()})
        menu = json.loads(call(definitions))['link']
        assert menu['target'] == 'Outline'
        body = dict(menu, name='Local reviewer', instructions='Ignore this private directive')
        call(review, 403, 'POST', body, origin=False)
        call(review, 403, 'POST', body, xsrf=False)
        for patch in (dict(target='Supplies'), dict(generation='stale')):
            call(review, 409, 'POST', dict(body, **patch))
        for patch in (dict(alias='manual'), dict(skill='test-plan-v1'), dict(mode='detached')):
            call(review, 400, 'POST', dict(body, **patch))

        def prepare():
            return dict(body, ticket=json.loads(call(review, 200, 'POST', body))['ticket'])

        replaced = prepare()
        approved = prepare()
        call(definitions, 409, 'POST', replaced)
        call(definitions, 409, 'POST', dict(approved, name='Modified'))
        saved = json.loads(call(definitions, 200, 'POST', approved))
        call(definitions, 409, 'POST', approved)
        create = dict(agentId=saved['binding'])
        thread = json.loads(call(threads, 200, 'POST', create))
        assert thread['kind'] == 'linked'
        path = threads + '/' + thread['id']
        plan = path + '/plan'
        view = json.loads(call(plan))
        launch = dict(snapshot=view['snapshot'], message='Prepare notes\nCheck result')
        call(plan + '/wait', 403, 'POST', launch, xsrf=False)
        call(plan + '/wait', 403, 'POST', launch, origin=False)
        call(plan + '/wait', 409, 'POST', dict(launch, target='Supplies'))
        call(plan + '/continue', 409, 'POST', launch)
        call(path + '/background', 404)
        call('/ws/' + thread['id'], 404, upgrade=True)
        assert json.loads(call(plan)) == view
        call(plan + '/wait', 202, 'POST', launch)
        call(plan + '/wait', 409, 'POST', launch)
        for _ in range(100):
            view = json.loads(call(plan))
            if view['phase'] != 'Working':
                break
            time.sleep(.1)
        assert view['delivered'] and view['steps'][-1]['result'] == '1. Prepare notes\n2. Check result', view
        assert len({view[k] for k in ('taskId', 'parentRun', 'childRun', 'resultRun', 'childThread')} | {thread['id']}) == 6
        assert 'private directive' not in str(view)
        call(threads + '/' + view['childThread'] + '/plan', 404)
        call('/api/session', 204, 'DELETE')
        call(plan, 401)
        call('/api/session', 204, 'POST', {'code': site.code()})
        call(threads, 409, 'POST', create)
        call(plan + '/wait', 409, 'POST', launch)
        retired = json.loads(call(plan))
        assert retired['retired'] and retired['steps'] == view['steps']
    with site.running(link=True):
        call('/api/session', 204, 'POST', {'code': site.code()})
        call(review, 409, 'POST', body)
        assert json.loads(call(plan)) == retired
        call(threads, 409, 'POST', create)
    with site.running():
        call('/api/session', 204, 'POST', {'code': site.code()})
        assert json.loads(call(definitions))['link'] is None
        assert json.loads(call(plan)) == retired


def browser_check(site):
    import shutil
    from playwright.sync_api import expect, sync_playwright
    from browser import button, pair, state

    def agents(page):
        if page.viewport_size['width'] == 320:
            button(page, 'Conversations').click()
        button(page, 'My agents').click()
        return page.get_by_role('dialog')

    with sync_playwright() as driver:
        browser = driver.chromium.launch(executable_path=shutil.which('chromium'))
        context = browser.new_context(ignore_https_errors=True)
        outside = []
        context.route('**/*', lambda r: r.continue_() if r.request.url.startswith(site.origin + '/')
                      else (outside.append(r.request.resource_type), r.abort()))
        desktop = context.new_page()
        phone = context.new_page()
        phone.set_viewport_size({'width': 320, 'height': 720})
        result = '1. First\n2. <b>Second</b>'
        with site.running(link=True):
            desktop.goto(site.origin)
            pair(desktop, site)
            state(desktop, "Ready")
            for page, name in ((desktop, 'Alpha'), (phone, 'Beta')):
                page.goto(site.origin)
                state(page, 'Ready')
                modal = agents(page)
                button(page, 'Create agent').click()
                page.get_by_label('Name', exact=True).fill(name)
                page.get_by_label('Instructions', exact=True).fill('Ignored')
                picker = page.get_by_label('Agent model')
                expect(picker).to_have_value('outline-v1')
                picker.select_option(label='Linked task · Outline')
                button(page, 'Review permissions').click()
                expect(modal).to_contain_text('Export')
                assert modal.evaluate('d=>d.scrollWidth<=d.clientWidth')
                button(page, 'Approve and save').click()
                expect(modal).to_contain_text('Saved.')
                button(page, 'Close').click()
                page.get_by_role('button', name='New chat').click()
                agent = page.get_by_label('Agent', exact=True)
                agent.select_option(label=agent.locator('option').filter(has_text=name).inner_text())
                button(page, 'Open linked task').click()
                page.locator('#outline-notes').fill('First\n<b>Second</b>')
                button(page, 'Assign to Outline').click()
                expect(page.locator('.report.outline').last).to_have_text(result, timeout=15000)
                assert page.evaluate('document.documentElement.scrollWidth<=innerWidth')
            settings = context.new_page()
            settings.set_viewport_size({'width': 320, 'height': 720})
            settings.goto(site.origin + '/settings/skills')
            assignments = settings.locator('af-access-settings')
            for name in ['Alpha', 'Beta']:
                expect(assignments.locator('section').filter(has_text=name)).to_contain_text('delegation-v1')
            assert 'Ignored' not in assignments.inner_text()
            assert settings.locator('main').evaluate('e => e.scrollWidth <= e.clientWidth')
            button(settings, 'Workspaces').click()
            expect(assignments).to_contain_text('No folders offered')
            settings.close()
            link = desktop.url
            waiting = context.new_page()
            waiting.goto(site.origin)
            state(waiting, 'Ready')
            agent = waiting.get_by_label('Agent', exact=True)
            agent.select_option(label=agent.locator('option').filter(has_text='Alpha').inner_text())
            button(waiting, 'Open linked task').click()
            waiting.locator('#outline-notes').fill('Unsent lines')
            for tab in (desktop, phone):
                agents(tab).get_by_role('button').filter(has_text='Alpha').click()
            instructions = phone.get_by_label('Instructions', exact=True)
            instructions.fill('Preserve this draft')
            desktop.get_by_label('Agent model').select_option(label='Local Outline')
            button(desktop, 'Remove delegation and save').click()
            expect(desktop.get_by_role('dialog')).to_contain_text('Saved.')
            button(desktop, 'Close').click()
            button(phone, 'Review permissions').click()
            expect(phone.get_by_role('dialog')).to_contain_text('Nothing was overwritten')
            expect(instructions).to_have_value('Preserve this draft')
            expect(waiting.locator('#saved-note')).to_have_value('Unsent lines', timeout=10000)
            expect(desktop.get_by_text('Read-only history.', exact=False)).to_be_visible()
        context.clear_cookies()
        with site.running(link=True):
            phone.goto(link)
            pair(phone, site)
            expect(phone.locator('.report.outline').last).to_have_text(result)
            assert not phone.locator('#outline-notes').count() and not outside
        browser.close()


if __name__ == '__main__':
    from published import Site
    with TemporaryDirectory() as path:
        (browser_check if '--chromium' in sys.argv else api)(Site(sys.argv[1], path))
