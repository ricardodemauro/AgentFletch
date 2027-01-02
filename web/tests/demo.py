"""Exercise only the published Linux demo in disposable homes. Optional local Chromium check."""
from contextlib import contextmanager
import json
import os
import re
from pathlib import Path
import shutil
import socket
import subprocess
import sys
from tempfile import TemporaryDirectory
import time

from published import Site


@contextmanager
def launch(site, env, *args):
    site.cookies.clear()
    with socket.socket() as port:
        port.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        port.bind(('127.0.0.1', site.port))
    with subprocess.Popen([site.output / 'start-demo', *args], env=env, cwd=site.data.parent,
                          stdout=subprocess.PIPE, stderr=subprocess.STDOUT) as process:
        try:
            for _ in range(200):
                assert process.poll() is None, 'Demo exited during startup'
                try:
                    site.request('/api/session')
                    break
                except ConnectionRefusedError:
                    time.sleep(.1)
            else:
                raise TimeoutError('Demo startup')
            code = site.code()
            assert code and site.data.stat().st_mode & 0o777 == 0o700
            assert (site.data / 'pairing.txt').stat().st_mode & 0o777 == 0o600
            yield code
        finally:
            if process.poll() is None:
                process.terminate()
            assert process.wait(timeout=15) == 0
        logs = process.stdout.read()
        assert code.encode() not in logs and b'private-sentinel' not in logs
        assert not (site.data / 'timers.sqlite').exists()


def prepare_reader(site, env):
    result = subprocess.run([site.output / 'start-demo', '--prepare-reader'], env=env,
                            capture_output=True, timeout=15, check=True, text=True)
    revision, = re.findall(r'^\./start-demo --reader ([0-9a-f]{32})$', result.stdout, re.M)
    note = site.data / 'owner-exports' / revision / 'manual' / 'README.md'
    assert note.read_text() == 'The demo opens on Tuesday.\n'
    return revision, note


def reader_check(site, env):
    revision, note = prepare_reader(site, env)
    def refuse(value=revision):
        result = subprocess.run([site.output / 'start-demo', '--reader', value], env=env,
                                capture_output=True, timeout=15)
        assert result.returncode and not (site.data / 'agentfletch.db').exists()

    refuse('../manual')
    refuse('0' * 32)
    note.parent.chmod(0o755)
    refuse()
    note.parent.chmod(0o700)
    note.chmod(0o644)
    refuse()
    note.chmod(0o600)
    hidden = note.with_name('.hidden')
    hidden.touch()
    refuse()
    hidden.unlink()
    outside = site.data / 'outside.txt'
    note.rename(outside)
    note.symlink_to(outside)
    refuse()
    note.unlink()
    note.hardlink_to(outside)
    refuse()
    note.unlink()
    outside.rename(note)
    with launch(site, env, '--reader', revision) as code:
        site.request('/api/session', 204, 'POST', {'code': code})
        assert not any(m['configured'] for m in json.loads(site.request('/api/models')))
        menu = json.loads(site.request('/api/definitions'))['menu']
        assert menu['alias'] == 'manual' and menu['skills'] == ['project-brief-v1', 'test-plan-v1']
    with launch(site, env, '--review-reader', revision) as code:
        site.request('/api/session', 204, 'POST', {'code': code})
        info = json.loads(site.request('/api/definitions'))
        assert info['menu']['oneFile'] and info['menu']['exportId'] == revision and info['provider'] is None
        assert not any(m['configured'] for m in json.loads(site.request('/api/models')))
        site.request('/api/read-once/access', 409, 'POST', dict(generation=info['menu']['generation']))
    other, _ = prepare_reader(site, env)
    assert other != revision
    with launch(site, env, '--reader', other) as code:
        site.request('/api/session', 204, 'POST', {'code': code})
        fields = dict(name='Reader', profileId='outline-v1', instructions='', generation=menu['generation'],
                      alias='manual', skill='')
        site.request('/api/definitions/review', 409, 'POST', fields)


def trust_demo(home, env):
    # Trust only this temporary certificate, only inside the disposable Chromium profile.
    nss = home / '.pki/nssdb'
    nss.mkdir(parents=True, exist_ok=True)
    for args in (['-N', '--empty-password'], ['-A', '-n', 'demo', '-t', 'P,,', '-i', str(home / 'demo.pem')]):
        subprocess.run(['certutil', '-d', 'sql:' + str(nss), *args], check=True, env=env)


def browser_check(site, env):
    from playwright.sync_api import expect, sync_playwright
    from browser import button, editor, pair, state

    home = site.data.parent
    trust_demo(home, env)
    with sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path=shutil.which('chromium'), env=env)
        context = browser.new_context(viewport={'width': 1200, 'height': 800})
        tab = context.new_page()
        outside = []
        context.on('request', lambda r: outside.append(True) if not r.url.startswith(site.origin + '/') else None)
        tab.on('websocket', lambda w: outside.append(True) if not w.url.startswith('wss://localhost:7246/') else None)
        with launch(site, env):
            tab.goto(site.origin)
            pair(tab, site)
            state(tab, 'Ready')
            access = tab.locator('.agent-details')
            expect(access.locator('summary')).to_contain_text('No key')
            access.locator('summary').press('Enter')
            expect(tab.get_by_role('region', name='Selected agent access')).to_contain_text('No external requests')
            tab.get_by_label('Agent', exact=True).select_option('Assistant')
            expect(access.locator('summary')).to_contain_text('Session setup required')
            tab.get_by_label('Agent', exact=True).select_option('Outline')
            sample = button(tab, 'Insert example notes')
            sample.click()
            expect(editor(tab)).to_have_value('Choose a date\nBook the room\nInvite the team')
            expect(sample).to_be_disabled()
            expect(tab.locator('article')).to_have_count(0)
            editor(tab).fill('Choose a date\nBook the room\nInvite guests')
            button(tab, 'Send').click()
            answers = tab.locator('article:not(.stream) ol li')
            expect(answers).to_have_text(['Choose a date', 'Book the room', 'Invite guests'])
            state(tab, 'Ready')
            assert '/t/' in tab.url
        backup = home / 'backup'
        shutil.copytree(site.data, backup)
        site.data.rename(home / 'stopped')
        shutil.copytree(backup, site.data)
        with launch(site, env):
            tab.set_viewport_size({'width': 320, 'height': 720})
            tab.reload()
            pair(tab, site)
            state(tab, 'Ready')
            expect(tab.locator('article.user')).to_have_count(1)
            expect(answers).to_have_text(['Choose a date', 'Book the room', 'Invite guests'])
            button(tab, 'Conversations').click()
            tab.locator('aside .primary').click()
            expect(sample).to_be_in_viewport()
            assert tab.evaluate('document.documentElement.scrollWidth <= innerWidth')
            # The same paired owner uses the actual editor in two browser tabs.
            def manage(page):
                if page.viewport_size['width'] == 320:
                    button(page, 'Conversations').click()
                button(page, 'My agents').click()
                return page.get_by_role('dialog')

            def choose(label):
                picker = tab.get_by_label('Agent', exact=True)
                option = picker.locator('option').filter(has_text=label)
                expect(option).to_have_count(1)
                picker.select_option(label=option.inner_text())

            modal = manage(tab)
            expect(modal).to_contain_text('No saved agents')
            button(tab, 'Create agent').press('Enter')
            name = tab.get_by_label('Name', exact=True)
            expect(name).to_be_focused()
            expect(modal).to_contain_text('ignores saved instructions')
            name.fill('Note helper')
            instructions = tab.get_by_label('Instructions', exact=True)
            instructions.fill('private-sentinel')
            assert modal.evaluate('(d) => d.scrollWidth <= d.clientWidth')
            assert instructions.evaluate("(t) => t.offsetWidth >= t.parentElement.clientWidth * 0.9")
            button(tab, 'Save agent').click()
            expect(modal).to_contain_text('Saved.')
            button(tab, 'Close').click()
            expect(button(tab, 'My agents')).to_be_focused()
            tab.locator('aside .primary').click()
            choose('Note helper · r1')
            expect(tab.locator('.agent-details')).to_contain_text('Local Outline')
            assert 'Note helper · r1' in editor(tab).get_attribute('placeholder')
            editor(tab).fill('Check facts\nSend report')
            button(tab, 'Send').click()
            expect(answers).to_have_text(['Check facts', 'Send report'])
            state(tab, 'Ready')
            first = tab.url
            expect(tab.locator('header b')).to_contain_text('Note helper · r1')
            other = context.new_page()
            other.goto(site.origin)
            desktop = manage(other)
            desktop.get_by_role('button').filter(has_text='Note helper').click()
            expect(other.get_by_label('Instructions', exact=True)).to_have_value('private-sentinel')
            other.get_by_label('Name', exact=True).fill('Review helper')
            other.get_by_label('Instructions', exact=True).fill('Saved in tab two')

            manage(tab)
            modal.get_by_role('button').filter(has_text='Note helper').click()
            instructions.fill('Unsaved <b>draft</b>')
            button(other, 'Save changes').click()
            expect(desktop).to_contain_text('Saved.')
            button(tab, 'Save changes').click()
            button(tab, 'Review current version').click()
            expect(modal).to_contain_text('Saved in tab two')
            expect(instructions).to_have_value('Unsaved <b>draft</b>')
            button(tab, 'Reload saved version and keep draft for reference').click()
            expect(instructions).to_have_value('Saved in tab two')
            expect(modal.locator('pre')).to_have_text('Unsaved <b>draft</b>')
            assert modal.evaluate('(d) => d.scrollWidth <= d.clientWidth')
            button(tab, 'Discard draft').click()
            button(tab, 'Close').click()
            tab.locator('aside .primary').click()
            choose('Review helper · r2')
            editor(tab).fill('New revision')
            button(tab, 'Send').click()
            expect(answers).to_have_text(['New revision'])
            state(tab, 'Ready')
            second = tab.url
            editor(tab).fill('Keep this unsent line')
            assert first != second
            desktop.get_by_role('button').filter(has_text='Review helper').click()
            button(other, 'Archive agent').click()
            expect(button(other, 'Keep agent')).to_be_focused()
            expect(desktop).to_contain_text('Previous chats remain readable')
            button(other, 'Keep agent').press('Enter')
            button(other, 'Archive agent').click()
            button(other, 'Confirm archive').click()
            expect(desktop).to_contain_text('Archived.')
            expect(desktop).to_contain_text('No saved agents')
            other.close()
            state(tab, 'Read only')
            expect(tab.locator('.notice')).to_contain_text('This agent revision is unavailable')
            copy = tab.get_by_label('Unsent draft')
            expect(copy).to_have_value('Keep this unsent line')
            expect(copy).not_to_be_editable()
            expect(button(tab, 'Send')).to_have_count(0)
        with launch(site, env):
            tab.set_viewport_size({'width': 1200, 'height': 800})
            tab.reload()
            pair(tab, site)
            for url, label, lines in [(second, 'Review helper · r2', ['New revision']),
                                      (first, 'Note helper · r1', ['Check facts', 'Send report'])]:
                if tab.url != url:
                    tab.goto(url)
                state(tab, 'Read only')
                expect(tab.locator('header b')).to_contain_text(label)
                expect(answers).to_have_text(lines)
                expect(tab.locator('article.user')).to_have_count(1)
                expect(editor(tab)).to_have_count(0)
                assert 'private-sentinel' not in tab.locator('body').inner_text()
        assert not outside
        from owner_read import exercise
        site.data = home / 'AgentFletch-Reader'
        revision, note = prepare_reader(site, env)
        note.write_text('Local fact <img src="/never">')
        other, _ = prepare_reader(site, env)
        revisions = iter([revision, other])
        exercise(site, browser, lambda: launch(site, env, '--reader', next(revisions)))
        browser.close()
        site.data = home / '.agentfletch-demo'


def verify(output, home, chromium):
    env = dict(PATH=os.environ['PATH'], HOME=str(home), DOTNET_CLI_TELEMETRY_OPTOUT='1',
               DOTNET_GENERATE_ASPNET_CERTIFICATE='false', DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE='true',
               AGENTFLETCH_LOCAL_SCHEDULES='Echo,Outline', AGENTFLETCH_PERSONAL='1', AGENTFLETCH_OWNER_EXPORT='invalid-inherited',
               OLLAMA_API_KEY='private-sentinel', OPENROUTER_API_KEY='private-sentinel')
    site = Site(output, home / '.agentfletch-demo')
    site.port, site.origin = 7246, 'https://localhost:7246'
    assert (site.output / 'START-HERE.md').is_file()
    def refuse(reason):
        result = subprocess.run([site.output / 'start-demo'], env=env, cwd=home, capture_output=True, timeout=15)
        assert result.returncode and reason in result.stderr

    refuse(b'certificate')
    assert not site.data.exists()
    subprocess.run(['dotnet', 'dev-certs', 'https', '-ep', home / 'demo.pem', '--format', 'PEM'],
                   cwd=home, env=env, stdout=subprocess.DEVNULL, check=True)
    site.data.symlink_to(home)
    refuse(b'insecure')
    site.data.unlink()
    site.data.mkdir(mode=0o700)
    refuse(b'unrecognized')
    site.data.rmdir()
    if chromium:
        browser_check(site, env)
    else:
        with launch(site, env) as code:
            site.request('/api/models', 401)
            site.request('/api/session', 204, 'POST', {'code': code})
            assert not any(m['configured'] for m in json.loads(site.request('/api/models')))
            model, = json.loads(site.request('/api/models'))
            assert model['workspace']['allowLocal'] and model['workspace']['preferred'] is None
            assert 'Personal assistant' not in json.loads(site.request('/api/agents'))
            assert not json.loads(site.request('/api/schedules/page/0'))['scripts']
            assert json.loads(site.request('/api/definitions'))['menu'] is None
        demo = site.data
        site.data = home / 'AgentFletch-Reader'
        reader_check(site, env)
        site.data = home / '.agentfletch-ollama'
        with launch(site, env, '--ollama') as cloud:
            site.request('/api/session', 204, 'POST', {'code': cloud})
            model, = json.loads(site.request('/api/models'))
            assert not model['configured'] and model['revision']
            assert site.data != demo and demo.exists()
        site.data = home / ".agentfletch-loopback"
        with launch(site, env, "--loopback") as local:
            site.request("/api/session", 204, "POST", {"code": local})
            model, = json.loads(site.request("/api/models"))
            assert not model["configured"] and model["id"] == "v1/loopback-ollama/llama3.2:1b"
        site.data = demo
        prepare = [site.output / 'start-demo', '--prepare-workspaces']
        subprocess.run(prepare, env=env, cwd=home, check=True, capture_output=True, timeout=15)
        assert subprocess.run(prepare, env=env, cwd=home, capture_output=True, timeout=15).returncode
        with launch(site, env) as new:
            assert new != code
            site.request('/api/session', 401, 'POST', {'code': code})
            site.request('/api/session', 204, 'POST', {'code': new})
            info = json.loads(site.request('/api/definitions'))
            assert info['menu']['aliases'] == ['guide', 'notice'] and info['provider'] is None
    site.data.chmod(0o755)
    refuse(b'insecure')


if __name__ == '__main__':
    with TemporaryDirectory(prefix='demo home ') as directory:
        verify(Path(sys.argv[1]), Path(directory), sys.argv[2:] == ['--chromium'])
    print('Private Linux demo passed.')
