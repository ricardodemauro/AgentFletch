"""Paired session model approval through Chromium and a terminal synthetic transport."""
import shutil
from pathlib import Path
import sys
from tempfile import TemporaryDirectory
import time

from playwright.sync_api import expect, sync_playwright

from browser import button, editor, pair, state
from ollama_setup import SECRET
from published import Site


def select_saved_model(page, name, label):
    if page.viewport_size['width'] == 320:
        button(page, 'Conversations').click()
    button(page, 'My agents').click()
    button(page, 'Create agent').click()
    modal = page.get_by_role('dialog')
    page.get_by_label('Name', exact=True).fill(name)
    page.get_by_label('Instructions', exact=True).fill(name + ' guide')
    picker = page.get_by_label('Agent model')
    expect(picker).to_have_value('outline-v1')
    picker.select_option(label=label)
    button(page, 'Review permissions').click()
    expect(modal).to_contain_text('Locality unverified' if 'loopback' in label else 'Google Gemini' if label.startswith('Google') else 'Ollama Cloud')
    expect(modal).to_contain_text('No tools')
    assert modal.evaluate('d => d.scrollWidth <= d.clientWidth')
    button(page, 'Approve and save').click()
    expect(modal).to_contain_text('Saved.')
    button(page, 'Close').click()
    page.get_by_role('button', name='New chat').click()
    agent = page.get_by_label('Agent', exact=True)
    agent.select_option(label=agent.locator('option').filter(has_text=name).inner_text())
    expect(page.locator('.routing')).to_contain_text(label)


def create(page, site, name, label):
    select_saved_model(page, name, label)
    listing = page.request.get(site.origin + '/api/definitions').json()
    return next(a['id'].replace('-', '') for a in listing['agents'] if a['name'] == name)


def run(site, fixture, browser):
    context = browser.new_context(ignore_https_errors=True)
    outside = []
    context.route('**/*', lambda r: r.continue_() if r.request.url.startswith(site.origin + '/')
                  else (outside.append(r.request.resource_type), r.abort()))
    desktop = context.new_page()
    phone = context.new_page()
    phone.set_viewport_size({'width': 320, 'height': 720})
    log = site.data / 'dispatches'

    def count():
        return len(log.read_text().splitlines()) if log.exists() else 0

    def settings(enabled):
        button(desktop, 'Ollama Cloud · ' + ('Key set' if enabled else 'Set up')).click()
        expect(desktop.get_by_role('dialog')).to_contain_text('separately approved saved agents')
        desktop.get_by_label('Ollama API key').fill(SECRET)
        desktop.get_by_role('checkbox').check()
        with desktop.expect_navigation():
            button(desktop, 'Replace session key' if enabled else 'Use for this session').click()

    with site.observed(SECRET, 'private-reasoning', fixture=fixture, ollama=True):
        desktop.goto(site.origin)
        pair(desktop, site)
        settings(False)
        for index, (page, name) in enumerate([(desktop, 'Alpha'), (phone, 'Beta')]):
            page.goto(site.origin)
            state(page, 'Ready')
            identity = create(page, site, name, 'Ollama Cloud · gpt-oss:120b')
            assert count() == index
            editor(page).fill('Owner ' + name)
            button(page, 'Send').click()
            reply = f'Ollama {name} {identity} ready'
            expect(page.locator('article:not(.user):not(.stream)').last).to_contain_text(reply)
            state(page, 'Ready')
            assert count() == index + 1
        link = phone.url
        # Duplicating a provider-bound definition must create a new, unprivileged draft.
        editor(phone).fill('Keep my message')
        button(phone, 'Conversations').click()
        button(phone, 'My agents').click()
        expect(phone).to_have_url(site.origin + '/agents')
        sheet = phone.get_by_role('dialog')
        sheet.locator('.entry').filter(has_text='Beta').click()
        button(phone, 'Duplicate agent').press('Enter')
        name = phone.get_by_label('Name', exact=True)
        expect(name).to_be_focused()
        expect(name).to_have_value('Copy of Beta')
        expect(phone.get_by_label('Instructions', exact=True)).to_have_value('Beta guide')
        expect(phone.get_by_label('Agent model')).to_have_value('outline-v1')
        phone.go_back()
        expect(sheet).to_contain_text('Choose Discard draft')
        expect(name).to_have_value('Copy of Beta')
        button(phone, 'Save agent').click()
        expect(sheet).to_contain_text('Saved.')
        listing = phone.request.get(site.origin + '/api/definitions').json()['agents']
        clone, = [a for a in listing if a['name'] == 'Copy of Beta']
        source, = [a for a in listing if a['name'] == 'Beta']
        assert clone['id'] != source['id'] and clone['profileId'] == 'outline-v1'
        assert not any(clone[k] for k in ('skill', 'alias', 'linked', 'destination'))
        assert source['destination'] and source['revision'] == 1
        sheet.locator('.entry').filter(has_text='Copy of Beta').click()
        button(phone, 'Archive agent').click()
        button(phone, 'Confirm archive').click()
        expect(sheet).to_contain_text('Archived.')
        phone.go_back()
        expect(phone).to_have_url(link)
        button(phone, 'My agents').press('Escape')
        expect(editor(phone)).to_have_value('Keep my message')
        editor(phone).fill('')
        assert count() == 2
        # Two editors open the same revision. The losing tab retains its exact unsent draft.
        editor(desktop).fill('Local draft only')
        other = context.new_page()
        other.goto(site.origin)
        for tab, guide in ((desktop, 'revised'), (other, 'preserve me')):
            button(tab, 'My agents').click()
            tab.get_by_role('dialog').get_by_role('button').filter(has_text='Alpha').click()
            tab.get_by_label('Instructions', exact=True).fill(guide)
        button(desktop, 'Review permissions').click()
        button(desktop, 'Approve and save').click()
        expect(desktop.get_by_role('dialog')).to_contain_text('Saved.')
        button(desktop, 'Close').click()
        button(other, 'Review permissions').click()
        expect(other.get_by_role('dialog')).to_contain_text('Nothing was overwritten')
        expect(other.get_by_label('Instructions', exact=True)).to_have_value('preserve me')
        expect(other.get_by_label('Agent model')).to_have_value('owner-ollama-gpt-oss-120b-v1')
        state(desktop, 'Read only')
        expect(desktop.locator('#retired-text')).to_have_value('Local draft only')
        expect(button(desktop, 'Send')).to_have_count(0)
        other.close()
        assert count() == 2
        editor(phone).fill('Hold')
        button(phone, 'Send').click()
        for _ in range(100):
            if count() == 3:
                break
            time.sleep(.05)
        assert count() == 3
        settings(True)
        state(phone, 'Read only')
        phone.reload()
        state(phone, 'Read only')
        assert (site.data / 'dispatches.cancelled').exists()
        expect(phone.locator('article')).to_contain_text([reply])
        expect(button(phone, 'Send')).to_have_count(0)
        assert all(a['retired'] for a in desktop.request.get(site.origin + '/api/definitions').json()['agents'])
    context.clear_cookies()
    with site.running(fixture, ollama=True):
        desktop.goto(link)
        pair(desktop, site)
        state(desktop, 'Read only')
        expect(desktop.get_by_text(reply, exact=True)).to_be_visible()
        assert count() == 3 and not outside


if __name__ == '__main__':
    with TemporaryDirectory() as temp, sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path=shutil.which('chromium'))
        run(Site(sys.argv[1], Path(temp) / 'owner'), Path(sys.argv[2]).resolve(), browser)
        browser.close()
    print('Saved session agents passed.')
