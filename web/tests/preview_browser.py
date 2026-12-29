"""Disposable loopback TLS gateway simulator. Never use as a hosting proxy."""
import asyncio
from contextlib import contextmanager
import os
from pathlib import Path
import shutil
import ssl
import subprocess
import sys
import time
from tempfile import TemporaryDirectory
from threading import Thread

from playwright.sync_api import expect, sync_playwright

from browser import button, editor, pair, state
from preview import HOST, ORIGIN, HEADER, Preview


@contextmanager
def gateway(site, home):
    # Separate trust store for this browser only. The gateway verifies Kestrel's
    # localhost certificate even though the application's Host is preview.test.
    def run(*args):
        subprocess.run(args, cwd=home, check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)

    run('dotnet', 'dev-certs', 'https', '-ep', str(home / 'local.pem'), '--format', 'PEM')
    run('openssl', 'req', '-x509', '-newkey', 'rsa:2048', '-nodes', '-days', '1',
        '-subj', '/CN=' + HOST, '-addext', 'subjectAltName=DNS:' + HOST,
        '-keyout', 'key.pem', '-out', 'edge.pem')
    db = home / '.pki/nssdb'
    db.mkdir(parents=True)
    run('certutil', '-N', '-d', 'sql:' + str(db), '--empty-password')
    run('certutil', '-A', '-d', 'sql:' + str(db), '-n', 'preview', '-t', 'P,,', '-i', 'edge.pem')
    edge = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    edge.load_cert_chain(home / 'edge.pem', home / 'key.pem')
    upstream = ssl.create_default_context(cafile=home / 'local.pem')

    async def copy(reader, writer):
        while chunk := await reader.read(65536):
            writer.write(chunk)
            await writer.drain()

    async def handle(reader, writer):
        target = None
        try:
            head = await reader.readuntil(b'\r\n\r\n')
            # One request per connection except for WebSocket upgrade.
            if HEADER.lower().encode() in head.lower():
                return
            if b'upgrade: websocket' not in head.lower():
                head = b'\r\n'.join(line for line in head.split(b'\r\n') if not line.lower().startswith(b'connection:'))
                head = head[:-2] + b"Connection: close\r\n\r\n"
            response, target = await asyncio.open_connection('127.0.0.1', site.port, ssl=upstream, server_hostname='localhost')
            target.write(head[:-2] + f'{HEADER}: {site.proof}\r\n\r\n'.encode())
            tasks = [asyncio.create_task(copy(reader, target)), asyncio.create_task(copy(response, writer))]
            await asyncio.wait(tasks, return_when=asyncio.FIRST_COMPLETED)
            for task in tasks:
                task.cancel()
            await asyncio.gather(*tasks, return_exceptions=True)
        except (OSError, asyncio.IncompleteReadError):
            pass
        finally:
            writer.close()
            if target:
                target.close()

    loop = asyncio.new_event_loop()
    server = loop.run_until_complete(asyncio.start_server(handle, '127.0.0.1', 0, ssl=edge))
    thread = Thread(target=loop.run_forever)
    thread.start()
    try:
        yield server.sockets[0].getsockname()[1]
    finally:
        loop.call_soon_threadsafe(loop.stop)
        thread.join()
        server.close()
        async def cleanup():
            pending = asyncio.all_tasks() - {asyncio.current_task()}
            for task in pending:
                task.cancel()
            await asyncio.gather(*pending, return_exceptions=True)
        loop.run_until_complete(cleanup())
        loop.close()


def check(site, fixture, browser):
    context = browser.new_context(viewport={'width': 390, 'height': 844}, has_touch=True)
    context.add_init_script('window.WebSocket=class extends WebSocket{constructor(...a){super(...a);window.ws=this}}')

    def open_tab():
        page = context.new_page()
        page.goto(ORIGIN)
        pair(page, site)
        state(page, 'Ready')
        assert page.evaluate('ws.url').startswith('wss://' + HOST + '/ws/')
        return page

    site.initialize()
    with site.run(fixture):
        tab = open_tab()
        expect(tab.get_by_text('Stored on the preview host', exact=False)).to_be_visible()
        expect(tab.locator('header .tag')).to_have_text('Offline mock')
        expect(tab.get_by_text('Charges may apply.', exact=False)).to_have_count(0)
        expect(tab.get_by_text('5 of 5 requests left', exact=False)).to_be_visible()
        editor(tab).fill('Packing table.')
        button(tab, 'Send').tap()
        expect(tab.locator('af-markdown th')).to_have_text(['Item', 'Qty'])
        expect(tab.locator('af-markdown td')).to_have_text(['Kit', '1'])
        expect(tab.get_by_text('3 of 5 requests left', exact=False)).to_be_visible()
        link = tab.evaluate('ws.url')
        tab.evaluate('ws.close()')
        state(tab, 'Disconnected')
        button(tab, 'Reconnect').tap()
        state(tab, 'Ready')
        expect(tab.locator('.checklist li')).to_have_count(1)
        tab.close()
    with site.run(fixture):
        tab = open_tab()
        assert tab.evaluate('ws.url') == link
        expect(tab.get_by_text('3 of 5 requests left', exact=False)).to_be_visible()
        expect(tab.locator('af-markdown td')).to_have_text(['Kit', '1'])
        peer = context.new_page()
        peer.goto(ORIGIN)
        state(peer, 'Ready')
        # Simulate a slow reader without changing any frames. Its composer
        # still offers Send until it learns that another tab started a run.
        editor(peer).fill('Competing turn')
        peer.evaluate('''() => {
          const deliver = ws.onmessage;
          const held = [];
          ws.onmessage = e => held.push(e);
          window.release = () => {
            ws.onmessage = deliver;
            for (const e of held) deliver.call(ws, e);
          };
        }''')
        hold = site.data / 'dispatches.hold'
        hold.touch()
        editor(tab).fill('Finish packing.')
        button(tab, 'Send').tap()
        until = time.monotonic() + 10
        while not (site.data / 'dispatches.waiting').exists():
            assert time.monotonic() < until
            time.sleep(.025)
        button(peer, 'Send').tap()
        peer.evaluate('window.release()')
        expect(peer.get_by_text('Request declined.', exact=False)).to_be_visible()
        expect(editor(peer)).to_have_value('Competing turn')
        state(peer, 'Working')
        hold.unlink()
        expect(tab.get_by_text('Packing complete.', exact=True)).to_be_visible()
        expect(tab.locator('.checklist summary')).to_contain_text('1 of 1 done')
        for page in (tab, peer):
            expect(page.get_by_text('1 of 5 requests left', exact=False)).to_be_visible()
            expect(page.get_by_text('A new turn needs two requests', exact=False)).to_be_visible()
            expect(page.locator('article.user')).to_have_count(2)
            editor(page).fill('Extra')
            expect(button(page, 'Send')).to_be_disabled()
        assert tab.evaluate('document.documentElement.scrollWidth <= innerWidth')
        # Bypass client controls using a real Pi command. The host must refuse spend.
        tab.evaluate("""ws.send(JSON.stringify({type:'prompt', id:'extra', message:'Over budget'}))""")
        expect(tab.get_by_text('Last run ended', exact=False)).to_be_visible()
        assert (site.data / 'dispatches').read_text().splitlines() == ['Ollama'] * 4
        button(tab, 'Conversations').tap()
        button(tab, 'Sign out').tap()
        expect(peer.get_by_label('Pairing code')).to_be_visible()
    context.close()


if __name__ == '__main__':
    with TemporaryDirectory() as data, TemporaryDirectory() as temp:
        site = Preview(sys.argv[1], data)
        with gateway(site, Path(temp)) as port, sync_playwright() as pw:
            browser = pw.chromium.launch(executable_path=shutil.which('chromium'),
                env={'HOME': temp, 'PATH': os.environ['PATH']},
                args=[f'--host-resolver-rules=MAP {HOST} 127.0.0.1:{port}'])
            check(site, Path(sys.argv[2]), browser)
            browser.close()
    print('PASS mock preview over TLS and WSS, tool, reconnect, restart and request budget')
