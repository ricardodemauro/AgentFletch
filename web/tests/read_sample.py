"""One synthetic file on the published test host. The process owns the fake port."""
from contextlib import contextmanager
import hashlib
import json
import os
from pathlib import Path
import shutil
import sqlite3
import subprocess
import sys
from tempfile import TemporaryDirectory, TemporaryFile
import time

from loopback import ROUTE, TAG, choose
from published import Site

FIXTURE = Path(sys.argv[2]).resolve()
BASE = '/api/read-sample/'
FACT = 'The demo opens on Tuesday.'
CITED = 'Tuesday (README.md, line 1).'


def setup(home):
    data = home / 'synthetic-read'
    data.mkdir(mode=0o700)
    root = data / 'manual'
    root.mkdir(mode=0o700)
    source = root / 'README.md'
    source.write_text(FACT + '\n')
    source.chmod(0o600)
    return Site(sys.argv[1], data)


@contextmanager
def running(site, case='success'):
    with TemporaryFile() as output:
        def log():
            return os.pread(output.fileno(), 65536, 0).decode()
        with site.running(FIXTURE, ollama='loopback', read_sample=case, diagnostics=output):
            code = site.code()
            yield log
        assert not any(s in log() for s in (code, str(site.data), FACT, TAG['digest'], 'refused headers',
                                            'Executing agent', 'When does the demo', 'traceparent'))


def api():
    with TemporaryDirectory() as home:
        site = setup(Path(home))
        call = site.request
        with site.running(ollama='loopback'):
            call('/api/session', 204, 'POST', {'code': site.code()})
            assert 'readSample' not in json.loads(call('/api/models'))[0]
            call(BASE + 'access', 404, 'POST', {})
            call(BASE + 'review', 404, 'POST', {})
        with running(site) as log:
            call(BASE + 'access', 401, 'POST', {})
            call(BASE + 'review', 401, 'POST', {})
            call('/api/session', 204, 'POST', {'code': site.code()})
            def model():
                return json.loads(call('/api/models'))[0]['revision']
            call('/api/ollama', 204, 'POST', dict(action='enable', revision=model(), route=ROUTE,
                                                   digest=TAG['digest'], consent=True))
            body = dict(generation=model())
            call(BASE + 'access', 409, 'POST', dict(generation='00000000-0000-0000-0000-000000000001'))
            call(BASE + 'access', 400, 'POST', dict(body, path='other.txt'))
            def access():
                offer = json.loads(call(BASE + 'access', 200, 'POST', body))
                assert set(offer) == {'nonce', 'revision', 'workspace', 'file', 'expiresUtc'}
                assert offer['workspace'] == 'manual' and offer['file'] == 'README.md'
                return dict(nonce=offer['nonce'], allowRead=True)

            def prepare():
                decision = access()
                review = json.loads(call(BASE + 'review', 200, 'POST', decision))
                assert review['nonce'] != decision['nonce']
                call(BASE + 'review', 409, 'POST', decision)
                return review

            source = site.data / 'manual/README.md'
            parked = source.with_suffix('.parked')
            source.rename(parked)
            decision = access()  # The file does not even exist at the offered path yet.
            for kwargs in [dict(origin=False), dict(xsrf=False)]:
                call(BASE + 'review', 403, 'POST', decision, **kwargs)
            for patch in [dict(allowRead=False), dict(path='other.txt'), dict(consent=True)]:
                call(BASE + 'review', 409, 'POST', dict(decision, **patch))
            call(BASE + 'approve', 409, 'POST', dict(nonce=decision['nonce'], consent=True))
            call(BASE + 'cancel', 204, 'POST', dict(nonce=decision['nonce']))
            parked.rename(source)
            call(BASE + 'review', 409, 'POST', decision)
            review = prepare()
            assert review['text'] == FACT + '\n' and review['model']['digest'] == TAG['digest']
            call(BASE + 'cancel', 204, 'POST', dict(nonce=review['nonce']))
            previous = review
            review = prepare()
            call(BASE + 'approve', 409, 'POST', dict(review=previous, consent=True))
            approval = dict(review=review, consent=True)
            for kwargs in [dict(origin=False), dict(xsrf=False)]:
                call(BASE + 'approve', 403, 'POST', approval, **kwargs)
            for patch in [dict(text='Other'), dict(prompt='Other'), dict(revision=2), dict(extra=True)]:
                call(BASE + 'approve', 409, 'POST', dict(approval, review=dict(review, **patch)))
            call(BASE + 'approve', 409, 'POST', dict(approval, consent=False))
            call(BASE + 'review', 409, 'POST', body)
            assert 'sample request' not in log()
            thread = json.loads(call(BASE + 'approve', 200, 'POST', approval))['id']
            call(BASE + 'approve', 409, 'POST', approval)
            assert review['nonce'] not in log() and log().count('sample request') == 2
            review = prepare()
            call('/api/session', 204, 'DELETE')
            call('/api/session', 204, 'POST', {'code': site.code()})
            call(BASE + 'approve', 409, 'POST', dict(review=review, consent=True))
            assert review['nonce'] not in log() and log().count('sample request') == 2
        with running(site) as log:
            call('/api/session', 204, 'POST', {'code': site.code()})
            entry, = json.loads(call('/api/threads'))
            assert entry['archived'] and entry['id'] == thread and entry['readSample']
            transcript = call('/api/threads/' + thread + '/history').decode()
            assert CITED in transcript and FACT not in transcript and TAG['digest'] not in transcript
            call('/api/threads', 409, 'POST', dict(agentId=entry['agentId']))
            call('/ws/' + thread, 404, upgrade=True)
            for action in ['recover', 'drain']:
                call('/api/threads/' + thread + '/' + action, 404, 'POST', dict(snapshot='stale'))
            assert 'sample request' not in log()


def journey(browser, width, case):
    from browser import button, pair, state
    from playwright.sync_api import expect
    with TemporaryDirectory() as home:
        site = setup(Path(home))
        context = browser.new_context(viewport=dict(width=width, height=780), has_touch=width == 320)
        page = context.new_page()
        page.set_default_timeout(7500)
        outside = []
        context.on('request', lambda r: outside.append(True) if not r.url.startswith(site.origin + '/') else None)

        def menu(tab):
            state(tab, 'Ready')
            if width == 320:
                button(tab, 'Conversations').click()

        mode = {'crash': 'hold', 'revoke': 'hold', 'replace': 'success'}.get(case, case)
        with running(site, mode) as log:
            page.goto(site.origin)
            pair(page, site)
            menu(page)
            button(page, 'Ollama loopback · Set up').click()
            choose(page, ROUTE, TAG)
            menu(page)
            button(page, 'Review sample README').click()
            dialog = page.get_by_role('dialog')
            expect(dialog).to_contain_text('Workspace manual')
            expect(dialog).not_to_contain_text(FACT)
            with page.expect_response('**/read-sample/review') as pending:
                button(dialog, 'Allow local read and preview').click()
            assert pending.value.status == 200
            consent = dialog.get_by_role('checkbox')
            send = button(dialog, 'Approve and run once')
            expect(send).to_be_disabled()
            for text in [FACT, hashlib.sha256((FACT + '\n').encode()).hexdigest(), TAG['digest'], 'When does the demo open?', 'Executing agent', 'could forward',
                         '127.0.0.1:11434', 'Expires ', '512 completion tokens']:
                expect(dialog).to_contain_text(text)
            assert dialog.evaluate('e => e.scrollWidth <= e.clientWidth') and 'sample request' not in log()
            if case == 'replace':
                source = site.data / 'manual/README.md'
                source.rename(source.with_suffix('.original'))
                source.write_text(FACT + '\n')
                source.chmod(0o600)
            if case == 'expire':
                time.sleep(2.2)
            if case == 'revoke':
                peer = context.new_page()
                peer.goto(site.origin)
                menu(peer)
                button(peer, 'Ollama loopback · On').click()
            consent.check()
            send.click()
            if mode in ('hold', 'blocked'):
                for _ in range(80):
                    if 'sample waiting' in log():
                        break
                    time.sleep(.04)
                assert 'sample waiting' in log()
                if case == 'crash':
                    site.crash()
                elif case == 'revoke':
                    with peer.expect_navigation():
                        button(peer, 'Remove loopback from session').click()
                    expect(dialog).not_to_be_visible()
                else:
                    with page.expect_response('**/read-sample/cancel') as cancelled:
                        button(dialog, 'Cancel').click()
                    assert cancelled.value.status == 204
            elif case == 'success':
                state(page, 'Read only')
                expect(page.locator('article.reply')).to_contain_text(CITED)
                assert '/t/' in page.url and '?' not in page.url
                assert page.evaluate('document.documentElement.scrollWidth <= innerWidth')
            else:
                expect(dialog).to_contain_text('No confirmed result')
            expected = 0 if case in ('blocked', 'expire', 'replace') else 1 if case == 'wrong-model' else 2
            assert log().count('sample request') == expected

        with sqlite3.connect(site.data / 'agentfletch.db') as db:
            assert db.execute('select Name, Status from ToolInvocations').fetchall() == (
                [('read_file', 3)] if expected == 2 else [])
            assert db.execute('select count(*) from Runs').fetchone() == (0 if case in ('expire', 'replace') else 1,)
        if case in ('success', 'lost', 'crash'):
            with running(site) as log:
                page.goto(site.origin)
                pair(page, site)
                menu(page)
                status = {'success': 'Completed', 'lost': 'Failed', 'crash': 'Interrupted'}[case]
                page.locator('nav button').filter(has_text='README check · ' + status).click()
                state(page, 'Read only')
                if case == 'success':
                    expect(page.locator('article.reply')).to_contain_text(CITED)
                else:
                    expect(page.get_by_text('No confirmed answer', exact=False)).to_be_visible()
                    expect(page.locator('article.reply')).to_have_count(0)
                assert 'sample request' not in log()
            with sqlite3.connect(site.data / 'agentfletch.db') as db:
                assert db.execute('select count(*) from Runs').fetchone() == (1,)
                assert db.execute('select count(*) from ToolInvocations').fetchone() == (1,)
        assert not outside
        context.close()


if __name__ == '__main__':
    api()
    if sys.argv[3:] == ['--chromium']:
        from playwright.sync_api import sync_playwright
        from demo import trust_demo
        with TemporaryDirectory() as home, sync_playwright() as pw:
            env = dict(HOME=home, PATH=os.environ['PATH'])
            subprocess.run(['dotnet', 'dev-certs', 'https', '-ep', Path(home) / 'demo.pem', '--format', 'PEM'],
                           stdout=subprocess.DEVNULL, check=True)
            trust_demo(Path(home), env)
            browser = pw.chromium.launch(executable_path=shutil.which('chromium'), env=env)
            for width in [1180, 320]:
                journey(browser, width, 'success')
            for case in ('blocked', 'revoke', 'expire', 'replace', 'wrong-model', 'lost', 'crash'):
                print(case, flush=True)
                journey(browser, 320, case)
            browser.close()
