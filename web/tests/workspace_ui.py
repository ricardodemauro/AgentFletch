"""Credential-free child for the synthetic Workspace browser test."""
import json
import os
from pathlib import Path
import sys

from playwright.sync_api import expect, sync_playwright
from browser import button, editor, snapshot, state

PROMPT = ('[plan] Read the README and restart notes. Make a three-step tester checklist for reconnecting '
          'without sending a message twice. Cite the file that supports each step. State what you did not test. '
          'Do not edit the files.')


def run(origin, thread=None):
    analyst = os.environ.get('TEST_ANALYST') == '1'
    agent = 'Workspace · Analyst · Project brief v1 · handbook' if analyst else 'Workspace · handbook'
    prompt = ('Read README.md and restart-notes.md in full. Give a short project brief for a new tester '
              'about reconnecting safely after a lost acknowledgement and a restart. Cite each file and '
              'line for its facts, identify what is unknown, and state what you did not test. '
              'Do not change files or the checklist.') if analyst else PROMPT
    assert __debug__ and not {'OLLAMA_API_KEY', 'OPENROUTER_API_KEY'}.intersection(os.environ)
    reopening = thread is not None
    with sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path='/usr/bin/chromium')
        page = browser.new_page(ignore_https_errors=True, viewport={'width': 390, 'height': 844})
        page.route('**/*', lambda r: r.continue_() if r.request.url.startswith(origin+'/') else r.abort())
        frames = []
        page.on('websocket', lambda ws: ws.on('framereceived', lambda f: frames.append(json.loads(f))))
        page.goto(origin + ('/t/'+thread if thread else ''))
        page.get_by_label('Pairing code').fill(Path('pairing.txt').read_text().strip())
        page.get_by_label('Pairing code').press('Enter')
        if not thread:
            state(page, 'Ready')
            page.get_by_label('Agent', exact=True).select_option(agent)
            expect(page.get_by_label('Model', exact=True)).to_have_value('v1/ollama/gpt-oss:120b')
            editor(page).fill(prompt)
            button(page, 'Send').click()
            expect(page.locator('article.user')).to_have_text(prompt, timeout=20000)
            expect(page.get_by_role('status')).to_have_text('Ready', timeout=460000)
            thread = page.url.split('/')[-1]
            ends = [f for f in frames if f['type'] == 'tool_execution_end']
            assert ends == [{'type': 'tool_execution_end'}] * len(snapshot(page)['workspaceReceipts'])
            assert any(f.get('assistantMessageEvent', {}).get('type') == 'text_delta' for f in frames)
        else:
            state(page, 'Read only')
            expect(page.locator('.notice')).to_contain_text('Saved history only')
        assert page.url == origin+'/t/'+thread
        expect(page.locator('article.user')).to_have_text(prompt)
        if not reopening:
            expect(page.locator('.checklist li')).to_have_count(0 if analyst else 3)
        else:
            assert not frames  # Saved history uses HTTP only. Verify checklist via the authorized snapshot.
        answer, = page.locator('article:not(.user) af-markdown').all_inner_texts()
        assert answer.strip() and snapshot(page)['status'] == 'Completed'
        result = json.dumps([thread, snapshot(page), answer], sort_keys=True)
        if not reopening:
            Path('ui.json').write_text(result)
        else:
            assert result == Path('ui.json').read_text()
        browser.close()


if __name__ == '__main__':
    try:
        run(*sys.argv[1:])
    except Exception as exc:
        import traceback
        Path("browser-stop").write_text(str([f.lineno for f in traceback.extract_tb(exc.__traceback__) if f.filename==__file__]))
        sys.exit(1)
