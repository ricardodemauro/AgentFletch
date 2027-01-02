"""Optional published editor walkthrough. Only a temporary local HTTPS host."""
import shutil
import sqlite3
import sys
from tempfile import TemporaryDirectory

from browser import button, editor, pair, state
from published import Site, reader_export
from playwright.sync_api import expect, sync_playwright


def run(site, browser):
    export, folder = reader_export(site)
    (folder / 'README.md').write_text('Local fact <img src="/never">')
    outside = site.data / 'outside.txt'
    outside.write_text('not for readers')
    (folder / 'link').symlink_to(outside)
    exercise(site, browser, lambda: site.running(export=export), direct=True)


def exercise(site, browser, start, *, direct=False):
    context = browser.new_context(ignore_https_errors=direct, viewport={'width': 1200, 'height': 850})
    external = []
    context.route('**/*', lambda r: r.continue_() if r.request.url.startswith(site.origin + '/')
                  else (external.append(r.request.resource_type), r.abort()))
    desktop = context.new_page()
    phone = context.new_page()
    phone.set_viewport_size({'width': 320, 'height': 720})

    def manage(page, name=None):
        if page == phone:
            button(page, 'Conversations').click()
        button(page, 'My agents').click()
        modal = page.get_by_role('dialog')
        if name:
            modal.get_by_role('button').filter(has_text=name).click()
        else:
            button(page, 'Create agent').click()
        return modal

    def create(page, name, recipe, read):
        modal = manage(page)
        page.get_by_label('Name', exact=True).fill(name)
        page.get_by_label('Instructions', exact=True).fill('Local guide')
        expect(page.get_by_role('checkbox')).not_to_be_checked()
        expect(page.locator('#recipe')).to_have_value('')
        if read:
            page.get_by_label('Read files in manual').check()
        page.locator('#recipe').select_option(recipe)
        if page == phone:
            page.route('**/api/definitions/review', lambda r: r.abort(), times=1)
            button(page, 'Review permissions').click()
            expect(modal.get_by_role('alert')).to_contain_text('Nothing was saved')
            expect(page.get_by_label('Name', exact=True)).to_have_value(name)
        button(page, 'Review permissions').click()
        expect(modal).to_contain_text('Current access')
        expect(modal).to_contain_text(recipe)
        assert modal.evaluate('d => d.scrollWidth <= d.clientWidth')
        expect(button(page, 'Back to edit')).to_be_focused()
        button(page, 'Approve and save').click()
        expect(modal).to_contain_text('Saved.')
        entry = modal.locator('.entry').filter(has_text=name)
        expect(entry).to_contain_text(recipe)
        if read:
            expect(entry).to_contain_text('Read files in manual')
        else:
            expect(entry).not_to_contain_text('manual')
        assert modal.evaluate('d => d.scrollWidth <= d.clientWidth')
        button(page, 'Close').click()
        page.locator('aside .primary').click()
        picker = page.get_by_label('Agent', exact=True)
        picker.select_option(label=picker.locator('option').filter(has_text=name).inner_text())
        page.locator('.agent-details summary').click()
        expect(page.locator('.agent-details')).to_contain_text('manual' if read else 'None')

        read_example = button(page, 'Insert read example')
        recipe_example = button(page, 'Insert skill command')
        expect(read_example).to_have_count(1 if read else 0)
        expect(recipe_example).to_be_visible()
        editor(page).fill('My unsent message')
        expect(recipe_example).to_be_disabled()
        if read:
            expect(read_example).to_be_disabled()
        editor(page).fill('')
        insert = read_example if read else recipe_example
        expect(insert).to_be_enabled()
        insert.focus()
        expect(insert).to_be_focused()
        insert.press('Enter')
        expect(editor(page)).to_be_focused()
        expect(editor(page)).to_have_value('read README.md' if read else 'skill')
        assert page.locator('main').evaluate('m => m.scrollWidth <= m.clientWidth')

    def send(page, command, text):
        if command:
            editor(page).fill(command)
        button(page, 'Send').click()
        expect(page.locator('article:not(.user):not(.stream)').last).to_contain_text(text)
        state(page, 'Ready')

    with start():
        desktop.goto(site.origin)
        pair(desktop, site)
        state(desktop, 'Ready')
        phone.goto(site.origin)
        create(phone, 'Reporter', 'project-brief-v1', True)
        example = editor(phone).input_value()
        send(phone, 'read ../outside.txt', 'Not read')
        title = phone.locator('nav button[aria-current=true] span')
        expect(title).to_have_text('File reader')
        send(phone, example, 'Local fact <img')
        expect(title).to_have_text('Read README.md')
        expect(phone.locator('article img')).to_have_count(0)
        send(phone, 'skill', 'Loaded project-brief-v1')
        send(phone, 'read link', 'Not read')
        expect(phone.locator('article:not(.user):not(.stream)')).to_have_count(4)
        expect(phone.locator('article.user')).to_have_count(4)
        first = phone.url
        create(desktop, 'Reviewer', 'test-plan-v1', False)
        send(desktop, None, 'Loaded test-plan-v1')
        send(desktop, 'read README.md', 'Command unavailable')
        settings = context.new_page()
        settings.goto(site.origin + '/settings/workspaces')
        panel = settings.locator('af-access-settings')
        expect(panel).to_contain_text('manual')
        expect(panel).to_contain_text('Reporter')
        expect(panel).not_to_contain_text('Reviewer')
        button(settings, 'Skills').click()
        expect(panel.locator('section').filter(has_text='Reporter')).to_contain_text('project-brief-v1')
        expect(panel.locator('section').filter(has_text='Reviewer')).to_contain_text('test-plan-v1')
        assert str(site.data) not in panel.inner_text()
        settings.close()
        second = desktop.url
        manage(phone, 'Reporter')
        phone.get_by_label('Instructions', exact=True).fill('Competing draft')
        button(phone, 'Review permissions').click()
        expect(button(phone, 'Approve and save')).to_be_visible()
        modal = manage(desktop, 'Reporter')
        desktop.get_by_role('checkbox').uncheck()
        button(desktop, 'Review permissions').click()
        expect(modal).to_contain_text('Read files in manual')
        button(desktop, 'Approve and save').click()
        expect(modal).to_contain_text('Saved.')
        button(phone, 'Approve and save').click()
        button(phone, 'Review current version').click()
        expect(phone.get_by_label('Instructions', exact=True)).to_have_value('Competing draft')
        phone.reload()
        state(phone, 'Read only')
        expect(phone.locator('article.user')).to_have_count(4)
    with start():
        desktop.goto(second)
        pair(desktop, site)
        state(desktop, 'Read only')
        expect(desktop.locator('article.user')).to_have_count(2)
        phone.goto(first)
        state(phone, 'Read only')
        expect(phone.locator('article.user')).to_have_count(4)
        expect(phone.locator('article img')).to_have_count(0)
        expect(phone.locator('body')).not_to_contain_text('not for readers')
        button(phone, 'Conversations').click()
        expect(title).to_be_visible()
        expect(title).to_have_text('Read README.md')
        expect(desktop.locator('nav')).to_contain_text('Read README.md')
        # A retired reader has no boxes left to clear. The owner can still
        # remove the binding without editing the name or instructions.
        button(phone, 'My agents').click()
        modal = phone.get_by_role('dialog')
        modal.locator('.entry').filter(has_text='Reporter').click()
        expect(modal).to_contain_text('Access ended')
        remove = button(phone, 'Remove reader access and save as Local Outline')
        expect(remove).to_be_enabled()
        assert modal.evaluate('d => d.scrollWidth <= d.clientWidth')
        remove.focus()
        remove.press('Enter')
        expect(modal).to_contain_text('Saved.')
        entry = modal.locator('.entry').filter(has_text='Reporter')
        expect(entry).to_contain_text('r3')
        expect(entry).not_to_contain_text('Access ended')
        entry.click()
        expect(modal).to_contain_text('No files, tools, skills or network')
        expect(phone.get_by_label('Instructions', exact=True)).to_have_value('Local guide')
        expect(phone.get_by_role('checkbox')).not_to_be_checked()
        expect(phone.locator('#recipe')).to_have_value('')
        phone.reload()
        state(phone, 'Read only')
        expect(phone.locator('article.user')).to_have_count(4)
    with sqlite3.connect(site.data / 'agentfletch.db') as db:
        assert db.execute('select count(*) from Runs').fetchone() == (6,)
        assert db.execute('select Name, count(*) from ToolInvocations where StartedUtc is not null '
                          'group by Name order by Name').fetchall() == [('load_skill', 2), ('read_file', 3)]
    context.close()
    assert not external


if __name__ == '__main__':
    with TemporaryDirectory() as directory, sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path=shutil.which('chromium'))
        run(Site(sys.argv[1], directory), browser)
        browser.close()
    print('Owner reader permissions, native commands and restart passed.')
