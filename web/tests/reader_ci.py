"""Real reader launch on the Linux CI runner's disk. Use its installed ChromeDriver
via W3C WebDriver. No package/browser download, global trust or remote service.
"""
import base64
import hashlib
import json
import os
from pathlib import Path
import re
import sqlite3
import subprocess
import sys
from tempfile import TemporaryDirectory
from urllib.request import build_opener, ProxyHandler, Request

from demo import Site, launch, prepare_reader


def exercise(site, env, driver):
    port = None
    for line in driver.stdout:
        match = re.search(r'started successfully on port (\d+)', line)
        if match:
            port = int(match[1])
            break
    assert port
    http = build_opener(ProxyHandler({}))
    root = f'http://127.0.0.1:{port}/session'

    def call(path, body=None, method=None):
        data = None if body is None else json.dumps(body).encode()
        request = Request(root + path, data, {'Content-Type': 'application/json'}, method=method)
        with http.open(request, timeout=25) as response:
            return json.load(response)['value']

    # Pin just this temporary home's HTTPS dev certificate in the disposable browser.
    pem = subprocess.check_output(['openssl', 'x509', '-in', site.data.parent / 'demo.pem', '-noout', '-pubkey'])
    der = subprocess.check_output(['openssl', 'pkey', '-pubin', '-outform', 'DER'], input=pem)
    pin = base64.b64encode(hashlib.sha256(der).digest()).decode()
    session = call('', {'capabilities': {'alwaysMatch': {'goog:chromeOptions': {'args': [
        '--headless', '--disable-background-networking', '--ignore-certificate-errors-spki-list=' + pin,
        '--host-resolver-rules=MAP * ~NOTFOUND, EXCLUDE localhost', '--no-proxy-server',
        '--window-size=1280,850']}}}})
    root += '/' + session['sessionId']
    call('/timeouts', {'implicit': 10000})

    def element(xpath):
        result = call('/element', {'using': 'xpath', 'value': xpath})
        return '/element/' + result['element-6066-11e4-a52e-4f735466cecf']

    def click(xpath):
        call(element(xpath) + '/click', {})

    def enter(xpath, text):
        call(element(xpath) + '/value', {'text': text})

    def pair(path):
        call('/url', {'url': site.origin + path})
        enter('//input[@aria-label="Pairing code"]', site.code() + '\ue007')

    revision, note = prepare_reader(site, env)
    (note.parent.parent / 'outside.txt').write_text('forbidden-sentinel')
    with launch(site, env, '--reader', revision):
        pair('/settings/workspaces')
        element('//af-access-settings//p[contains(., "manual")]')
        click('//button[normalize-space()="Manage agents"]')
        click('//button[normalize-space()="Create agent" and not(@disabled)]')
        enter('//*[@id="agent-name"]', 'Reporter')
        enter('//*[@id="agent-instructions"]', 'Local only')
        click('//fieldset//input[@type="checkbox"]')
        click('//select[@id="recipe"]/option[@value="project-brief-v1"]')
        click('//button[normalize-space()="Review permissions" and not(@disabled)]')
        element('//dialog//section[contains(., "manual") and contains(., "project-brief-v1")]')
        click('//button[normalize-space()="Approve and save" and not(@disabled)]')
        element('//dialog//button[contains(., "Reporter")]')
        click('//dialog//button[normalize-space()="Close"]')
        click('//aside/button[contains(., "New chat")]')
        click('//select[@aria-label="Agent" and not(@disabled)]/option[contains(., "Reporter")]')
        for command, expected in [('read README.md', 'Tuesday'), ('skill', 'Loaded project-brief-v1'),
                                  ('read ../outside.txt', 'Not read')]:
            enter('//textarea[@aria-label="Message" and not(@readonly)]', command + '\ue007')
            element(f'//article[not(contains(@class,"user")) and contains(., "{expected}")]')
            element('//span[@role="status" and text()="Ready"]')
        path = call('/url').removeprefix(site.origin)
        assert path.startswith('/t/')
        assert 'forbidden-sentinel' not in call(element('//body') + '/text')
        call('/goog/cdp/execute', {'cmd': 'Emulation.setDeviceMetricsOverride', 'params': {
            'width': 320, 'height': 740, 'deviceScaleFactor': 1, 'mobile': True}})
        call('/url', {'url': site.origin + '/settings/skills'})
        element('//section[h3[starts-with(normalize-space(), "Custom · Reporter · r1 ·")] and contains(., "project-brief-v1")]')
        assert call('/execute/sync', {'script': 'const m=document.querySelector("main");'
                                     'return innerWidth === 320 && m.scrollWidth <= m.clientWidth;', 'args': []})
    with launch(site, env, '--reader', revision):
        pair(path)
        element('//span[@role="status" and text()="Read only"]')
        element('//article[contains(., "Tuesday")]')
    assert note.read_text() == 'The demo opens on Tuesday.\n'
    with sqlite3.connect(site.data / 'agentfletch.db') as db:
        assert db.execute('SELECT count(*) FROM Runs').fetchone() == (3,)
        assert db.execute('SELECT Name FROM ToolInvocations WHERE StartedUtc IS NOT NULL ORDER BY Name').fetchall() == [
            ('load_skill',), ('read_file',), ('read_file',)]

    # The acceptance host owns a fake daemon and a separate synthetic root.
    import read_sample
    os.environ['HOME'] = env['HOME']
    call('/cookie', method='DELETE')
    call('/goog/cdp/execute', {'cmd': 'Emulation.clearDeviceMetricsOverride', 'params': {}})
    site = read_sample.setup(Path(env['HOME']))
    dialog = '//af-read-sample/dialog[@open]'
    with read_sample.running(site) as log:
        pair('/')
        click('//af-ollama-settings/button[contains(., "Set up")]')
        click('//button[normalize-space()="Check installed models"]')
        click(f'//dialog//select/option[@value="{read_sample.ROUTE}"]')
        click('//af-ollama-settings//input[@type="checkbox" and not(@disabled)]')
        click('//button[normalize-space()="Use selected model" and not(@disabled)]')
        click('//button[normalize-space()="Review sample README"]')
        element(dialog + '//p[contains(., "Workspace manual")]')
        assert read_sample.FACT not in call(element(dialog) + '/text')
        click(dialog + '//button[normalize-space()="Cancel"]')
        element('//af-read-sample/dialog[not(@open)]')
        call('/goog/cdp/execute', {'cmd': 'Emulation.setDeviceMetricsOverride', 'params': {
            'width': 320, 'height': 740, 'deviceScaleFactor': 1, 'mobile': True}})
        click('//button[@aria-label="Conversations"]')
        click('//aside[contains(@class,"show")]//button[normalize-space()="Review sample README"]')
        click(dialog + '//button[normalize-space()="Allow local read and preview" and not(@disabled)]')
        element(dialog + '//pre[contains(., "Tuesday")]')
        send = dialog + '//button[normalize-space()="Approve and run once"]'
        element(send + '[@disabled]')
        assert call('/execute/sync', {'script': 'const m=document.querySelector("af-read-sample dialog");'
                                     'return innerWidth === 320 && m.scrollWidth <= m.clientWidth;', 'args': []})
        assert 'sample request' not in log()
        click(dialog + '//input[@type="checkbox"]')
        click(send + '[not(@disabled)]')
        result = f'//article[contains(., "{read_sample.CITED}")]'
        element(result)
        path = call('/url').removeprefix(site.origin)
        assert path.startswith('/t/') and log().count('sample request') == 2
    with read_sample.running(site) as log:
        pair(path)
        element('//span[@role="status" and text()="Read only"]')
        element(result)
        assert 'sample request' not in log()
    with sqlite3.connect(site.data / 'agentfletch.db') as db:
        assert db.execute('SELECT count(*) FROM Runs').fetchone() == (1,)
        assert db.execute('SELECT Name, Status FROM ToolInvocations').fetchall() == [('read_file', 3)]

    # Two disjoint assignments. Each run needs its own disclosure decision. The test executable
    # supplies only a terminal Google handler and exclusively owns port 11434.
    call('/cookie', method='DELETE')
    call('/goog/cdp/execute', {'cmd': 'Emulation.clearDeviceMetricsOverride', 'params': {}})
    with TemporaryDirectory() as isolated:
        site, exports = read_sample.manifest_site(Path(isolated))
        with read_sample.running(site, 'manifest') as log:
            pair('/settings/providers')
            click('//af-ollama-settings/button[contains(., "Google Gemini")]')
            google = '//dialog[@open and @aria-label="Google Gemini"]'
            click(google + f'//option[@value="{read_sample.GOOGLE}"]')
            enter(google + '//input[@type="password"]', read_sample.KEY)
            click(google + '//input[@type="checkbox" and not(@disabled)]')
            click(google + '//button[normalize-space()="Use for this session"]')
            element('//af-ollama-settings/button[contains(., "Key set")]')
            call('/url', {'url': site.origin + '/settings/workspaces'})
            click('//button[normalize-space()="Manage agents"]')
            for alias in ['guide', 'notice']:
                click('//button[normalize-space()="Create agent" and not(@disabled)]')
                enter('//*[@id="agent-name"]', alias.title() + ' reader')
                enter('//*[@id="agent-instructions"]', read_sample.INSTRUCTIONS)
                click(f'//select[@id="review-file"]/option[@value="{alias}"]')
                element('//details//p[contains(., "two model calls")]')
                click('//button[normalize-space()="Review permissions" and not(@disabled)]')
                element(f'//section[contains(., "{alias}/README.md")]')
                click('//button[normalize-space()="Approve and save" and not(@disabled)]')
                element(f'//af-read-sample[label[contains(., "{alias.title()} reader")]]')
            click('//button[contains(@class, "entry") and contains(., "Guide reader")]')
            element('//select[@id="review-file"]/option[@value="" and @disabled]')
            element('//p[contains(., "guide/README.md") and contains(., "Archive to revoke")]')
            click('//button[normalize-space()="Back to agents"]')
            call('/url', {'url': site.origin + '/'})
            click('//select[@aria-label="Agent" and not(@disabled)]/option[@value="Outline"]')
            composer = '//textarea[@aria-label="Message" and not(@readonly)]'
            enter(composer, 'Original conversation\ue007')
            element('//article[contains(., "Original conversation")]')
            element('//span[@role="status" and text()="Ready"]')
            original = call('/url')
            assert original.startswith(site.origin + '/t/')
            enter(composer, 'Local unsent draft')
            click('//aside/button[contains(., "My agents")]')
            paths = []
            for adapter, mobile in [('google', False), ('cloud', False), ('cloud', True), ('local', True)]:
                cloud = adapter == 'cloud'
                if cloud and not mobile:
                    call('/url', {'url': site.origin + '/settings/providers'})
                    click('//af-ollama-settings/button[contains(., "Ollama Cloud")]')
                    panel = '//dialog[@open and @aria-label="Ollama Cloud"]'
                    enter(panel + '//input[@type="password"]', read_sample.CLOUD_KEY)
                    click(panel + '//input[@type="checkbox" and not(@disabled)]')
                    click(panel + '//button[normalize-space()="Use for this session"]')
                    element('//af-ollama-settings/button[contains(., "Ollama Cloud") and contains(., "Key set")]')
                    call('/url', {'url': site.origin + '/agents'})
                elif cloud:
                    call('/goog/cdp/execute', {'cmd': 'Emulation.setDeviceMetricsOverride', 'params': {
                        'width': 320, 'height': 740, 'deviceScaleFactor': 1, 'mobile': True}})
                    call('/url', {'url': site.origin + '/agents'})
                elif mobile:
                    call('/url', {'url': site.origin + '/settings/providers'})
                    click('//af-ollama-settings/button[contains(., "Ollama loopback")]')
                    loop = '//dialog[@open and @aria-label="Ollama loopback"]'
                    click(loop + '//button[normalize-space()="Check installed models"]')
                    click(loop + f'//option[@value="{read_sample.ROUTE}"]')
                    click(loop + '//input[@type="checkbox" and not(@disabled)]')
                    click(loop + '//button[normalize-space()="Use selected model"]')
                    element('//af-ollama-settings/button[contains(., "· On")]')
                    call('/goog/cdp/execute', {'cmd': 'Emulation.setDeviceMetricsOverride', 'params': {
                        'width': 320, 'height': 740, 'deviceScaleFactor': 1, 'mobile': True}})
                    call('/url', {'url': site.origin + '/agents'})
                alias, day = ('notice', 'Friday') if mobile else ('guide', 'Tuesday')
                control = f'//af-read-sample[label[contains(., "{alias.title()} reader")]]'
                result = f'//article[contains(., "{day} (README.md, line 1).")]'
                enter(control + '//input[@aria-label="README question"]', 'When does it close?' if mobile else read_sample.QUESTION)
                label = 'Review Ollama Cloud read' if cloud else 'Review README access'
                click(control + f'//button[normalize-space()="{label}" and not(@disabled)]')
                element(dialog + f'//p[contains(., "{alias.title()} reader revision 1") and contains(., "Workspace {alias}")]')
                click(dialog + '//button[normalize-space()="Allow local read and preview" and not(@disabled)]')
                element(dialog + f'//pre[contains(., "{day}")]')
                disclosure = 'ollama.com/v1/chat/completions' if cloud else '127.0.0.1' if mobile else '55 days'
                element(dialog + f'//p[contains(., "{disclosure}")]')
                assert log().count('google request') == (0 if adapter == 'google' else 2) and 'sample request' not in log()
                assert log().count('cloud read request') == (0 if adapter == 'google' else 4 if not cloud else 2 if mobile else 0)
                assert call('/execute/sync', {'script': 'const m=document.querySelector("af-read-sample dialog[open]");'
                                             'return m.scrollWidth <= m.clientWidth;', 'args': []})
                click(dialog + '//input[@type="checkbox"]')
                click(send + '[not(@disabled)]')
                try:
                    element(result)
                except Exception:
                    print('Reviewed read reached mock transports:', log().count('google request'), log().count('sample request'))
                    raise
                element('//span[@role="status" and text()="Read only"]')
                path = call('/url').removeprefix(site.origin)
                assert path.startswith('/t/')
                paths.append((path, result))
                if adapter == 'google':
                    guide_path = path
                    call('/back', {})
                    element('//article[contains(., "Original conversation")]')
                    assert call('/url') == original
                    assert call(element(composer) + '/property/value') == 'Local unsent draft'
            assert len({url for url, _ in paths}) == 4
            call('/url', {'url': site.origin + '/agents'})
            click('//button[contains(@class, "entry") and contains(., "Guide reader")]')
            click('//*[@id="archive-agent"]')
            click('//button[normalize-space()="Confirm archive" and not(@disabled)]')
            element('//p[@role="status" and contains(., "Archived.")]')
            element('//af-read-sample[label[contains(., "Notice reader")]]')
            assert 'Guide reader' not in call(element('//af-agent-editor') + '/text')
            assert log().count('cloud read request') == 4
            assert log().count('google request') == log().count('sample request') == 2
        with read_sample.running(site, 'manifest') as log:
            pair(path)
            element(result)
            element('//span[@role="status" and text()="Read only"]')
            for url, answer in paths[:-1]:
                call('/url', {'url': site.origin + url})
                element(answer)
                element('//span[@role="status" and text()="Read only"]')
            assert 'cloud read request' not in log()
            call('/url', {'url': site.origin + '/agents'})
            click('//button[contains(@class, "entry") and contains(., "Notice reader")]')
            element('//p[contains(., "no current file assignment")]')
            assert 'sample request' not in log() and 'google request' not in log()
        with sqlite3.connect(site.data / 'agentfletch.db') as db:
            assert db.execute('SELECT count(*) FROM Runs').fetchone() == (5,)
            assert db.execute('SELECT Name, Status FROM ToolInvocations').fetchall() == [('read_file', 3)] * 4
        assert (exports / 'guide/README.md').read_text() == read_sample.FACT + '\n'
    call('', method='DELETE')


if __name__ == '__main__':
    with TemporaryDirectory() as directory:
        home = Path(directory)
        env = dict(HOME=directory, PATH=os.environ['PATH'], DOTNET_CLI_TELEMETRY_OPTOUT='1',
                   DOTNET_GENERATE_ASPNET_CERTIFICATE='false', DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE='true')
        subprocess.run(['dotnet', 'dev-certs', 'https', '-ep', home / 'demo.pem', '--format', 'PEM'],
                       cwd=home, env=env, stdout=subprocess.DEVNULL, check=True)
        site = Site(sys.argv[1], home / 'AgentFletch-Reader')
        site.port, site.origin = 7246, 'https://localhost:7246'
        with subprocess.Popen(['chromedriver', '--port=0'], env=env, text=True,
                              stdout=subprocess.PIPE, stderr=subprocess.DEVNULL) as process:
            try:
                exercise(site, env, process)
            finally:
                process.terminate()
    print('Reader grant, scoped read and recipe, refusal and retired history passed.')
