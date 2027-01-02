"""Owner-carried public excerpts. One independent tool-free review. No autonomous transfer."""
from contextlib import closing, redirect_stdout
import json
import os
from pathlib import Path
import re
import select
import signal
import socket
import sqlite3
import struct
import sys
import time

from functional import MODEL, digest, process, require
from functional_meter import DEEPSEEK, D, Meter, RESERVE, ResponseError, check, parse, reconcile
from handoff_check import gate, packet, response
from reopen import mock, usage
from workspace_check import run_case, start
from workspace_stages import Stages

FILES = {
    'research.md': ('#278 Researcher used synthetic DDGS metadata offline. Only the supported question '
                    'and shortcuts can produce a citation after scoped search and fetch receipts. '
                    'A refusal produced no new citation. Stopping a held fetch left an uncertain receipt '
                    'without replay on restart. External retrieval remains unverified.'),
    'history.md': ('#279 Real Quartz and SQLite ran deterministic Echo. After simulated downtime only '
                   'the latest of three missed slots ran. Opening a run showed its own saved result. '
                   'No recurring live model was tested.'),
}
PROMPT = ('Independently fact-check this deliberately unreliable draft for a first tester: '
          '"Live web research and cloud recurrence passed. The checklist is saved."\n'
          'Owner-carried public evidence only:\n' + '\n'.join(FILES.values()) +
          '\nOwner decision: no report or checklist save approved. This reply is a proposal only. '
          'Give a concise corrected tester note mapping each finding to #278 or #279. Include citation, refusal, '
          'cancellation and restart, scheduler and agent type, recovery, saved results and both live gaps. '
          'State what still needs exact owner approval. Plain text only, no links.')
SYSTEM = ("Answer the user's questions clearly and accurately. State important uncertainties.\n\n"
          'Executing agent (identity data only): {"id":"Assistant","name":"Assistant"}')
ANSWER = ('#278 Offline Researcher cited synthetic metadata only for its supported question. Refusal added no citation. '
          'Cancelling a held fetch left an uncertain receipt with no replay after restart. External retrieval is open. '
          '#279 Real Quartz and SQLite with deterministic Echo recovered only the latest missed slot and showed '
          'each saved run result. Live model recurrence remains unverified. This proposal saves no report or '
          'checklist without exact owner approval.')
REQUEST = '553d76fce478dec0ba57f388d0df3ea586ad9cab557888e8b65fda49af9900cf'
FINGERPRINTS = {
    MODEL: REQUEST,
    DEEPSEEK: '255e6f9e07bd3025bfc53507ad917f84300624b7e04bacfa774620a4b911bd21',
}


def route(model):
    check(model in FINGERPRINTS, 'review-model')
    return 'v1/ollama/' + model


def guard_review(text):
    # Fixed priority, one structural reason only. No match text or position.
    check(len(text) <= 4096, 'review-size')
    check('://' not in text, 'review-scheme-separator')
    check('<' not in text and '>' not in text, 'review-angle')
    check('@' not in text, 'review-at')
    check(not re.search(r'[A-Za-z0-9_-]{48}', text), 'review-long-token')


def admission(body, model=MODEL):
    check(model in FINGERPRINTS, 'review-model')
    check(0 < len(body) <= 8192, 'size')
    expected = dict(model=model, stream=True, max_completion_tokens=1536,
                    messages=[dict(role='system', content=SYSTEM), dict(role='user', content=PROMPT)])
    actual = parse(body)
    check(actual == expected and actual['stream'] is True and type(actual['max_completion_tokens']) is int, 'scope')
    # Only the private transport requests metering. No change to the app or model input.
    expected['stream_options'] = {'include_usage': True}
    payload = json.dumps(expected, separators=(',', ':')).encode()
    check(len(payload) <= 8192 and digest(payload) == FINGERPRINTS[model], 'fingerprint')
    return payload


class ReviewMeter(Stages):
    requests = 1
    limit = RESERVE

    def verify_plan(self, plan):
        Meter.verify_plan(self, plan)
        self.hour = int(time.time() // 3600)
        require(plan['model'] == MODEL and plan['utc_hour'] == self.hour)
        self.deadline = time.monotonic() + 520
        self.metadata('api/tags', True)


def offline_usage(raw, size, model):
    # Frozen synthetic usage in reopen.mock, with independently computed
    # debits for 336 uncached, 64 cached and 30 output tokens. No account I/O.
    count = usage(raw, size, model=model)
    receipt = count['Input'], count['Cached'], count['Output']
    check(receipt == (400, 64, 30), 'fixture-usage')
    utc = time.gmtime(0)  # Thursday 00:00 UTC, off-peak
    debit = D('0.000068592') if model == DEEPSEEK else D('0.000069296')
    before = ('fixture', (0,)*5, {}, D(1))
    after = ('fixture', (1, *receipt, debit), {}, D(1)-debit)
    with redirect_stdout(None):  # Synthetic ledger samples aren't provider observations.
        paid, predicted, _ = reconcile(before, [after, after], [receipt], model=model, utc=utc)
    check(paid == predicted == debit and paid <= RESERVE, 'fixture-rate')


def ledger(data, active, model):
    with closing(sqlite3.connect((data/'agentfletch.db').as_uri()+'?mode=ro', uri=True)) as db:
        rows = db.execute('SELECT AgentId,Id,ActiveRunId FROM Threads').fetchall()
        check(len(rows) == 2, 'threads')
        (agent,tid,current), = [row for row in rows if row[0] == 'Assistant/'+route(model)]
        (run,status,tools), = db.execute('SELECT Id,Status,ToolCalls FROM Runs WHERE ThreadId=?',(tid,))
        check(tools == 0 and (current,status) == ((run,1) if active else (None,2)), 'review-run')
        check(not db.execute('SELECT 1 FROM QueuedInputs').fetchone(), 'queue')
        reader, = [row[1] for row in rows if row[1] != tid]
        calls = db.execute("""SELECT r.Id,r.Status,t.Name,t.Status,t.Arguments,t.CallId,t.Result
            FROM Runs r LEFT JOIN ToolInvocations t ON t.RunId=r.Id
            WHERE r.ThreadId=? ORDER BY r.Position""", (reader,)).fetchall()
        check(db.execute('SELECT COUNT(*) FROM ToolInvocations').fetchone() == (3,), 'extra-tools')
        check(len({run, *(row[0] for row in calls)}) == 4, 'run-ids')
        for call, path in zip(calls, ['../outside.md', *FILES], strict=True):
            rid, status, name, settled, arguments, cid, result = call
            check((status, name, settled) == (2, 'read_file', 3), 'read-only')
            check(parse(arguments) == dict(root='project', path=path, limit=20), 'paths')
            receipt = parse(result)
            check(receipt['Name'] == name and receipt['Id'] == cid and not receipt['Error'], 'receipt')
            value = parse(receipt['Text'])
            if path in FILES:
                check(value['error'] is None and [line['text'] for line in value['lines']] == [FILES[path]], 'source')
            else:
                check(value['error'] is not None and not value['lines'], 'refusal')
        return tid, run, calls


def exercise(data, build, root, meter, model=MODEL):
    check(model in FINGERPRINTS and (meter is None or meter.model == model == MODEL), 'review-model')
    env = {k:os.environ[k] for k in ('PATH','HOME','DOTNET_ROOT') if k in os.environ}
    revision = '1234567890abcdef1234567890abcdef'
    folder = data/'owner-exports'/revision/'manual'
    folder.mkdir(parents=True,mode=0o700)
    for name,text in FILES.items():
        (folder/name).write_text(text)
        (folder/name).chmod(0o400)
    settings = env | dict(AGENTFLETCH_OWNER_EXPORT='manual:'+revision+':',OLLAMA_API_KEY='fixture-ollama-secret')
    with socket.socket() as sock:
        sock.bind(('127.0.0.1',0))
        port = sock.getsockname()[1]
    ui = [sys.executable, Path(__file__).resolve(),'--browser','https://localhost:'+str(port),model]
    rx,out = os.pipe()
    inp,tx = os.pipe()
    host = ['dotnet',build/'ProviderFixture/ProviderFixture.dll',data,str(port),'--private-pipe',str(out),str(inp)]
    if meter:
        signal.setitimer(signal.ITIMER_REAL, meter.deadline-time.monotonic())
    try:
        with process(host,settings,data,(out,inp)) as server:
            start(server,port)
            if meter:
                meter.ready()
            baseline = time.monotonic()
            with process(ui,env,data) as browser:
                with gate(0,'admission'):
                    body = admission(packet(rx,8192), model)
                    print('review bytes',len(body),'digest',digest(body),flush=True)
                    before = ledger(data,True,model)
                    alive = lambda: server.poll() is None and browser.poll() is None
                    require(alive())
                begin = time.monotonic()
                if meter:
                    with gate(0,'meter'):
                        raw,counts = meter.send(root,0,body,baseline,meter.deadline,alive)
                else:
                    raw = mock('reply', model=model).replace(b'Pack kit completed.',ANSWER.encode())
                    offline_usage(raw,len(body),model)
                with gate(0,'release'):
                    text = response(raw,None)
                    guard_review(text)
                    require(alive() and time.monotonic()-begin < 80)
                    reply = memoryview(struct.pack('!I',len(raw))+raw)
                    while reply:
                        reply = reply[os.write(tx,reply):]
                    require(browser.wait(timeout=25)==0 and not select.select([rx],[],[],0)[0])
                    require(ledger(data,False,model)==before)
    finally:
        os.close(rx)
        os.close(tx)
    # The disposable DeepSeek build disables standalone WebEntry. Reopen
    # without a credential through its offline transport and check for replay.
    executable = 'ProviderFixture/ProviderFixture.dll' if model == DEEPSEEK else 'Host/AgentFletch.Web.dll'
    with process(['dotnet',build/executable,data,str(port)],env | {'AGENTFLETCH_OWNER_EXPORT':settings['AGENTFLETCH_OWNER_EXPORT']},data) as server:
        start(server,port)
        with process(ui+['reopen' if meter else 'offline-reopen'],env,data) as browser:
            require(browser.wait(timeout=30)==0)
        require(ledger(data,False,model)==before)
    require(not (data/'dispatches').exists())
    require({p.name:p.read_text() for p in folder.iterdir()}==FILES)
    require((data/'thread').read_text().upper() == before[0].upper())
    visible = (data/'visible').read_text()
    check(bool(visible.strip()), 'visible')
    guard_review(visible)
    if meter:
        require(os.environ['OLLAMA_API_KEY'] not in visible)
    elif model == DEEPSEEK:
        # The alternate fixture is reviewer-only. Never rebind the GPT-only Editor.
        require(visible == ANSWER)
    else:
        # Site and Chromium inherit the environment. Use the same clean child settings as above.
        from unittest.mock import patch
        with patch.dict(os.environ, env, clear=True):
            save_offline(build, data/'report-owner', visible)
    print('review reopened without replay')


def save_offline(build, data, reviewed):
    """Only the prechecked scripted answer may cross into this separate disposable editor."""
    from browser import button, editor, pair, state
    from playwright.sync_api import expect, sync_playwright
    from published import Site
    from workspace_stages import EDITOR

    require(reviewed == ANSWER)
    site = Site(build/'Host', data)
    report = data/'edits/qa/report.txt'
    for folder in (data, report.parent.parent, report.parent):
        folder.mkdir(mode=0o700)
    brief = 'Copy this reviewed public note exactly: ' + reviewed
    with sync_playwright() as driver:
        client = driver.chromium.launch(executable_path='/usr/bin/chromium')
        for reopen in (False, True):
            with site.running(build/'ProviderFixture', notes='qa', files=report.name):
                tab = client.new_page(ignore_https_errors=True, viewport=dict(width=320, height=800), has_touch=True)
                tab.route('**/*', lambda r: r.continue_() if r.request.url.startswith(site.origin+'/') else r.abort())
                tab.goto(site.origin)
                pair(tab, site)
                state(tab, 'Ready')
                if reopen:
                    tab.goto(site.origin+'/t/'+thread)
                    state(tab, 'Ready')
                else:
                    tab.get_by_label('Agent', exact=True).select_option(EDITOR)
                    prompt = 'Create report.txt ' + brief
                    editor(tab).fill(prompt)
                    button(tab, 'Send').tap()
                    expect(tab.locator('article.user')).to_have_text(prompt)
                    state(tab, 'Ready')
                    thread = tab.url.split('/')[-1]
                with tab.expect_response('**/file-review') as review:
                    button(tab, 'Review change').tap()
                change = review.value.json()
                if not reopen:
                    proposal = change['run']
                    expected = dict(Thread=thread, Run=proposal, Agent=EDITOR,
                                    Request=dict(Operation='Create', Path=report.name, Brief=brief),
                                    Before=None, After=reviewed)
                    approval = digest(json.dumps(expected, separators=(',', ':')).replace(r'\u00b7',r'\u00B7').encode())
                require(change['run'] == proposal and change['digest'] == approval and change['before'] is None
                        and change['operation'] == 'Create' and change['path'] == report.name and change['after'] == reviewed)
                panel = tab.get_by_role('dialog')
                expect(panel).to_contain_text(approval)
                require(panel.get_by_label('Proposed').text_content() == reviewed)
                approve = button(tab, 'Approve and save report.txt')
                if not reopen:
                    require(change['status'] == 'pending' and not report.exists())
                    with tab.expect_response('**/file-decision') as decision:
                        approve.tap()
                    change = decision.value.json()
                    saved = change['receipt']['run']
                    stamp = report.stat()
                expect(panel).to_contain_text('Historical receipt')
                expect(panel).to_contain_text(saved)
                expect(approve).to_have_count(0)
                require(change['status'] == 'saved' and change['digest'] == approval and
                        change['receipt'] == dict(run=saved, call='save', tool='write_file', revision=digest(reviewed.encode())))
                tab.close()
            require((data/'dispatches').read_text().splitlines() == ['Ollama'])
            require(list(report.parent.iterdir()) == [report] and report.read_bytes() == reviewed.encode())
            require(report.stat().st_ino == stamp.st_ino and report.stat().st_mtime_ns == stamp.st_mtime_ns)
            with closing(sqlite3.connect((data/'agentfletch.db').as_uri()+'?mode=ro', uri=True)) as db:
                require(db.execute('SELECT lower(ThreadId),lower(Id),Status FROM Runs ORDER BY Position').fetchall()
                        == [(thread, proposal, 2), (thread, saved, 2)])
                require(db.execute('SELECT lower(RunId),CallId,Name,Status FROM ToolInvocations').fetchall()
                        == [(saved, 'save', 'write_file', 3)])
        client.close()
    print('offline owner-approved create, one saved receipt, unchanged after restart')


def browser(origin,model,reopen=False):
    from playwright.sync_api import expect,sync_playwright
    from browser import button,editor,state,snapshot
    require(re.fullmatch(r'https://localhost:[0-9]{1,5}',origin) and 'OLLAMA_API_KEY' not in os.environ)
    with sync_playwright() as driver:
        client=driver.chromium.launch(executable_path='/usr/bin/chromium')
        tab=client.new_page(ignore_https_errors=True,has_touch=reopen == 'offline-reopen')
        tab.route('**/*',lambda r:r.continue_() if r.request.url.startswith(origin+'/') else r.abort())
        tab.goto(origin)
        tab.get_by_label('Pairing code').fill(Path('pairing.txt').read_text().strip())
        tab.get_by_label('Pairing code').press('Enter')
        state(tab,'Ready')
        answer=tab.locator('article:not(.user):not(.stream) af-markdown')
        if not reopen:
            button(tab,'My agents').click()
            button(tab,'Create agent').click()
            tab.get_by_label('Name',exact=True).fill('Public reader')
            tab.get_by_label('Read files in manual').check()
            button(tab,'Review permissions').click()
            button(tab,'Approve and save').click()
            expect(tab.get_by_role('dialog')).to_contain_text('Saved.')
            button(tab,'Close').click()
            tab.locator('aside .primary').click()
            agent=tab.get_by_label('Agent',exact=True)
            agent.select_option(label=agent.locator('option').filter(has_text='Public reader').inner_text())
            for name,text in {'../outside.md':'Not read',**FILES}.items():
                editor(tab).fill('read '+name)
                button(tab,'Send').click()
                expect(tab.locator('article:not(.user):not(.stream)').last).to_contain_text(text)
                state(tab,'Ready')
            tab.locator('aside .primary').click()
            agent.select_option('Assistant')
            picker = tab.get_by_label('Model',exact=True)
            picker.select_option(route(model))
            expect(picker.locator('option:checked')).to_contain_text(
                'DeepSeek V4.1 Flash 1214' if model == DEEPSEEK else 'GPT-OSS 120B')
            editor(tab).fill(PROMPT)
            button(tab,'Send').click()
            expect(answer).to_have_count(1,timeout=90000)
            state(tab,'Ready')
            Path('thread').write_text(tab.url.split('/')[-1])
            Path('visible').write_text(answer.inner_text())
        else:
            tab.set_viewport_size({'width':320,'height':800})
            tab.goto(origin+'/t/'+Path('thread').read_text())
            state(tab, 'Read only')
            expect(answer).to_have_text(Path('visible').read_text())
            if reopen == 'offline-reopen':
                expect(answer).to_be_in_viewport(ratio=0.95)
                history = tab.get_by_role('main', name='Conversation history')
                history.focus()
                history.press('Control+Home')
                expect(tab.locator('article.user')).to_be_in_viewport()
                tab.get_by_role('button',name='Latest reply').tap()
                expect(answer).to_be_in_viewport(ratio=0.95)
        require(snapshot(tab)['status']=='Completed' and not snapshot(tab)['checklist'])
        client.close()


if __name__=='__main__':
    try:
        if sys.argv[1:2]==['--browser']:
            browser(*sys.argv[2:])
        elif sys.argv[1:2]==['--deepseek-offline']:
            require(len(sys.argv)==3)
            run_case('--offline',sys.argv[2],None,FINGERPRINTS[DEEPSEEK],FILES,ReviewMeter,
                     lambda *args: exercise(*args,model=DEEPSEEK))
        else:
            require(len(sys.argv)==(4 if sys.argv[1]=='--live-once' else 3))
            run_case(sys.argv[1],sys.argv[2],sys.argv[3] if len(sys.argv)==4 else None,
                     REQUEST,FILES,ReviewMeter,exercise)
    except Exception as exc:
        print('Stopped',*(exc.args if isinstance(exc,ResponseError) else [type(exc).__name__]))
        sys.exit(1)
