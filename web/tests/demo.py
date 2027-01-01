"""Exercise only the published Linux demo in disposable homes. Optional local Chromium check."""
from contextlib import contextmanager
import json
import os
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


def browser_check(site, env):
    from playwright.sync_api import expect, sync_playwright
    from browser import button, editor, pair, state

    # Trust only this temporary certificate, only inside the disposable Chromium profile.
    home = site.data.parent
    nss = home / '.pki/nssdb'
    nss.mkdir(parents=True, exist_ok=True)
    for args in (['-N', '--empty-password'], ['-A', '-n', 'demo', '-t', 'P,,', '-i', str(home / 'demo.pem')]):
        subprocess.run(['certutil', '-d', 'sql:' + str(nss), *args], check=True, env=env)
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
            expect(access.locator('summary')).to_contain_text('Model unavailable')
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
            # Simulate a separate owner settings client while this chat is open.
            settings = tab.context.new_page()
            settings.goto(site.origin)
            def post(path, data, expected=200):
                status, result = settings.evaluate("""async ([path, data]) => {
                    const token = document.cookie.split('; ').find(x => x.startsWith('__Host-XSRF-TOKEN=')).split('=')[1];
                    const response = await fetch(path, {method: 'POST', headers: {'Content-Type': 'application/json',
                        'X-XSRF-TOKEN': token}, body: JSON.stringify(data)});
                    return [response.status, await response.json()];
                }""", [path, data])
                assert status == expected
                return result
            endpoint = site.origin + '/api/definitions'
            draft = dict(name='Note helper', instructions='private-sentinel', profileId='outline-v1')
            agent = post(endpoint, draft)
            tab.reload()
            state(tab, 'Ready')
            picker = tab.get_by_label('Agent', exact=True)
            picker.select_option(agent['binding'])
            expect(tab.locator('.agent-details')).to_contain_text('Local Outline')
            assert 'Note helper · r1' in editor(tab).get_attribute('placeholder')
            editor(tab).fill('Check facts\nSend report')
            button(tab, 'Send').click()
            expect(answers).to_have_text(['Check facts', 'Send report'])
            state(tab, 'Ready')
            expect(tab.locator('header b')).to_contain_text('Note helper · r1')
            item = endpoint + '/' + agent['id']
            edit = draft | dict(expectedBinding=agent['binding'], name='Review helper')
            latest = post(item, edit)
            assert post(item, edit, 409) == {'code': 'revision_conflict'}
            settings.close()
            state(tab, 'Disconnected')
        with launch(site, env):
            tab.set_viewport_size({'width': 1200, 'height': 800})
            tab.reload()
            pair(tab, site)
            state(tab, 'Read only')
            expect(tab.locator('.notice')).to_contain_text('This agent revision is unavailable')
            expect(tab.locator('header b')).to_contain_text('Note helper · r1')
            expect(answers).to_have_text(['Check facts', 'Send report'])
            expect(tab.locator('article.user')).to_have_count(1)
            tab.locator('aside .primary').click()
            picker.select_option(latest['binding'])
            editor(tab).fill('New revision')
            button(tab, 'Send').click()
            expect(answers).to_have_text(['New revision'])
            expect(tab.locator('header b')).to_contain_text('Review helper · r2')
            assert 'private-sentinel' not in tab.locator('body').inner_text()
        browser.close()
        assert not outside


def verify(output, home, chromium):
    env = dict(PATH=os.environ['PATH'], HOME=str(home), DOTNET_CLI_TELEMETRY_OPTOUT='1',
               DOTNET_GENERATE_ASPNET_CERTIFICATE='false', DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE='true',
               AGENTFLETCH_LOCAL_SCHEDULES='Echo,Outline', AGENTFLETCH_PERSONAL='1',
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
            assert 'Personal assistant' not in json.loads(site.request('/api/agents'))
            assert not json.loads(site.request('/api/schedules/page/0'))['scripts']
        demo = site.data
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
        with launch(site, env) as new:
            assert new != code
            site.request('/api/session', 401, 'POST', {'code': code})
            site.request('/api/session', 204, 'POST', {'code': new})
    site.data.chmod(0o755)
    refuse(b'insecure')


if __name__ == '__main__':
    with TemporaryDirectory(prefix='demo home ') as directory:
        verify(Path(sys.argv[1]), Path(directory), sys.argv[2:] == ['--chromium'])
    print('Private Linux demo passed.')
