"""Paired HTTP review panel. No browser/model credentials shared."""
import json
import os
from pathlib import Path
import sys

from deepseek_fixture import LABEL
from browser import button, expect, state, sync_playwright

PROMPT = ('Pass this review to Analyst with zero history. Have Analyst read README.md once in full '
          'and return the staging requirement. Summarize it citing README.md. No changes. '
          'On transfer and return, use a nested brief with five nonblank strings. Describe the '
          'task in objective, the source or findings in relevantContext, the decision to review '
          'staging in priorDecisions, the read-only scope in constraints and the cited summary '
          'needed in expectedResult. Relay these brief rules to Analyst.')


def run(origin, thread=None):
    assert __debug__ and not {'OLLAMA_API_KEY', 'OPENROUTER_API_KEY'}.intersection(os.environ)
    linked = os.environ.get('TEST_LINKED') == '1'
    if linked:
        import linked_check
    with sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path='/usr/bin/chromium')
        page = browser.new_page(ignore_https_errors=True, viewport={'width': 390, 'height': 844})
        page.route('**/*', lambda r: r.continue_() if r.request.url.startswith(origin+'/') else r.abort())
        reopening = thread is not None
        page.goto(origin + ('/t/'+thread if reopening else ''))
        field = page.get_by_label('Pairing code')
        field.fill(Path('pairing.txt').read_text().strip())
        field.press('Enter')
        if not reopening:
            state(page, 'Ready')
            page.get_by_label('Agent', exact=True).select_option(('Linked' if linked else 'Handoff')+' · QA Lead → Analyst · handbook')
            button(page, 'New project review').click()
        label = LABEL if os.environ.get('TEST_DEEPSEEK') == '1' else 'GPT-OSS 120B'
        expect(page.locator('header .tag.remote')).to_have_text('Ollama · '+label, timeout=15000)
        if not reopening:
            page.get_by_label('Review request').fill(linked_check.PROMPT if linked else PROMPT)
            with page.expect_response(lambda r: r.url.endswith('/plan/wait' if linked else '/review/prompt')) as admitted:
                button(page, 'Assign review' if linked else 'Pass review').click()
            assert admitted.value.status == 202
            thread = page.url.split('/')[-1]
        report = page.locator('.report')
        expect(report).to_be_visible(timeout=(525000 if linked else 365000) if not reopening else 15000)
        state(page, 'QA Lead · Ready')
        assert page.url == origin+'/t/'+thread
        response = page.request.get(origin+'/api/threads/'+thread+('/plan' if linked else '/review'))
        assert response.ok
        view = response.json()
        del view['snapshot']  # New host epoch on restart.
        assert view['owner'] == 'QA Lead' and view['canSave']
        assert view['checklist'] == dict(version=0, items=[])
        if linked:
            expect(report).to_have_text(linked_check.REPORT)
        else:
            assert not view['queued']
            assert [s['owner'] for s in view['steps']] == ['QA Lead', 'Analyst', 'QA Lead']
        answer = view['steps'][-1]['result']
        assert answer and 'README.md' in answer and 'README.md' in report.inner_text()
        result = json.dumps([thread, view], sort_keys=True)
        if reopening:
            assert Path('ui.json').read_text() == result
        else:
            Path('ui.json').write_text(result)
        browser.close()


if __name__ == '__main__':
    run(*sys.argv[1:])
