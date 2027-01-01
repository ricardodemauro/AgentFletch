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


def run(origin, thread=None, denial=None):
    assert __debug__ and not {'OLLAMA_API_KEY', 'OPENROUTER_API_KEY'}.intersection(os.environ)
    edge = os.environ.get('TEST_REVIEW','handoff')
    detached = edge == 'detached'
    if detached:
        import detached_check as case
    elif edge == 'linked':
        import linked_check as case
    else:
        assert edge == 'handoff'
        case = None
    panel = {'linked':'/plan','detached':'/background','handoff':'/review'}[edge]
    action = {'linked':'/wait','detached':'/detach','handoff':'/prompt'}[edge]
    with sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path='/usr/bin/chromium')
        page = browser.new_page(ignore_https_errors=True, viewport={'width': 390, 'height': 844})
        page.route('**/*', lambda r: r.continue_() if r.request.url.startswith(origin+'/') else r.abort())
        reopening = thread is not None
        page.goto(origin + ('/t/'+thread if reopening else ''))
        field = page.get_by_label('Pairing code')
        field.fill(Path('pairing.txt').read_text().strip())
        if denial:
            assert denial == 'denied' and reopening
            with page.expect_response(origin+'/api/threads') as loaded:
                field.press('Enter')
            catalog = loaded.value
            assert catalog.ok and catalog.json() == []
            assert page.request.get(origin+'/api/threads/'+thread+panel).status == 404
            browser.close()
            return
        field.press('Enter')
        if not reopening:
            state(page, 'Ready')
            page.get_by_label('Agent', exact=True).select_option(('Background' if detached else edge.title())+' · QA Lead → Analyst · handbook')
            button(page, 'New project review').click()
        label = LABEL if os.environ.get('TEST_DEEPSEEK') == '1' else 'GPT-OSS 120B'
        expect(page.locator('header .tag.remote')).to_have_text('Ollama · '+label, timeout=15000)
        if not reopening:
            request = page.get_by_label('Review request')
            prompt = case.PROMPT if case else PROMPT
            if os.environ.get("TEST_HYBRID") == "1":
                from hybrid_check import request as hybrid_request
                prompt = hybrid_request(edge)
            request.fill(prompt)
            assert request.input_value() == prompt
            with page.expect_response(lambda r: r.url.endswith(panel+action)) as admitted:
                button(page, 'Assign review' if case else 'Pass review').click()
            assert admitted.value.status == 202
            thread = page.url.split('/')[-1]
        if reopening and detached:
            resume = button(page, 'Resume review')
            expect(resume).to_be_visible(timeout=15000)
            archived = page.request.get(origin+'/api/threads/'+thread+panel)
            assert archived.ok
            prior_id, prior = json.loads(Path('ui.json').read_text())
            saved = archived.json()
            assert prior_id == thread and saved['recovery']['action'] == 'reopen'
            assert all(saved[key] == prior[key] for key in ('taskId','steps','status','delivered','checklist'))
            assert not saved['canCancel'] and not saved['canSave']
            with page.expect_response(lambda r: r.url.endswith(panel+'/reopen')) as reopened:
                resume.click()
            assert reopened.value.status == 202
        report = page.locator('.report')
        expect(report).to_be_visible(timeout=(1120000 if os.environ.get("TEST_HYBRID") == "1" else 525000 if case else 365000) if not reopening else 15000)
        state(page, 'QA Lead · Ready')
        assert page.url == origin+'/t/'+thread
        response = page.request.get(origin+'/api/threads/'+thread+panel)
        assert response.ok
        view = response.json()
        del view['snapshot']  # New host epoch on restart.
        assert view['owner'] == 'QA Lead' and view['canSave']
        assert view['checklist'] == dict(version=0, items=[])
        answer = view['steps'][-1]['result']
        if case:
            assert report.text_content() == answer
            if os.environ.get("TEST_HYBRID") == "1":
                from hybrid_check import verified_report
            else:
                from linked_check import verified_report
            verified_report(answer)
        else:
            assert not view['queued']
            assert [s['owner'] for s in view['steps']] == ['QA Lead', 'Analyst', 'QA Lead']
            assert answer and 'README.md' in answer and 'README.md' in report.inner_text()
        result = json.dumps([thread, view], sort_keys=True)
        if reopening:
            assert Path('ui.json').read_text() == result
        else:
            Path('ui.json').write_text(result)
        browser.close()


if __name__ == '__main__':
    run(*sys.argv[1:])
