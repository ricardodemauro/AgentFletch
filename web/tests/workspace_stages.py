"""Single-use QA Lead → owner review → Editor. No authority flows between chats."""
from contextlib import closing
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
from urllib import request as http

from functional import MODEL, digest, process, require
from functional_meter import Meter, NoRedirect, RESERVE, ResponseError, check, estimate, managed_proxy, parse
from handoff_check import gate, packet, response, settled_exchange
from reopen import usage
from workspace_check import comparable, extend, receipt, reserve, run_case, start

QA = 'Workspace · QA Lead · Test plan v1 · handbook'
EDITOR = 'Workspace Editor · qa · v1'
FILES = {'README.md': 'Setup\nCheck the staging build\nExpected result\nDashboard opens\n'}
PROMPT = ('[plan] Read README.md in full. Save exactly one pending checklist item with ID setup. '
          'Use line 2 verbatim, then " → ", then line 4 verbatim as its title. Do not edit files.')
TITLE = 'Check the staging build → Dashboard opens'
ITEM = dict(id='setup', title=TITLE, status='pending')
BEFORE = 'Staging build\nDashboard loads slowly\nRecord the time.\n'
AFTER = BEFORE.replace('loads slowly', 'opens')
BRIEF = 'Replace line 2 with Dashboard opens exactly. Keep all other lines and the final newline.'
FIRST = '44ae02533cc82f09e4e717f4989d07e8512b61f42000cbb6300b1138c1f21f15'
EDIT = '552c0c295e71051395ecbd708d4dae2004cd913977806dc2ad0f3d2e9ba4b0e0'


class Stages(Meter):
    requests = 6
    limit = requests * RESERVE

    def verify_plan(self, plan):
        super().verify_plan(plan)
        require(plan['model'] == MODEL and plan['editor'] == EDIT and plan['note'] == digest(BEFORE.encode()))
        self.hour = int(time.time() // 3600)
        require(plan['utc_hour'] == self.hour)
        self.deadline = time.monotonic() + 520
        self.metadata('api/tags', True)

    def metadata(self, path, catalog=False):
        require(path == ('api/tags' if catalog else 'pricing'))
        headers = {'Host': 'ollama.com'}
        if catalog:
            key = os.environ['OLLAMA_API_KEY']
            require(0 < len(key) <= 4096 and all('!' <= c <= '~' for c in key))
            headers['Authorization'] = 'Bearer ' + key
        request = http.Request('https://ollama.com/' + path, headers=headers)
        request.set_proxy(managed_proxy(self.proxy), 'http')
        with http.build_opener(http.ProxyHandler({}), NoRedirect).open(request, timeout=8) as result:
            raw = result.read(4000001)
            require(result.status == 200 and len(raw) <= 4000000)
            require(result.headers.get_content_type() == ('application/json' if catalog else 'text/html'))
            if catalog:
                matches = [r for r in parse(raw)['models'] if r.get('name') == MODEL]
                check(len(matches) == 1 and matches[0].get('model', MODEL) == MODEL, 'catalog')
            else:
                prices(re.sub(r'\s+', ' ', re.sub('<[^>]*>', ' ', raw.decode())))

    def send(self, root, i, body, baseline, deadline, alive):
        started = time.monotonic()
        self.metadata('pricing')

        def ready():
            check(alive() and time.monotonic()-baseline < 20, 'stale')
            check(int(time.time() // 3600) == self.hour and time.gmtime().tm_min < 55, 'hour')
            check(0 <= i < self.requests <= 6 and deadline-time.monotonic() >= (self.requests-i)*80, 'remaining')
            check(self.spent <= i*RESERVE and (i+1)*RESERVE <= self.limit, 'reservation')
            check(self.before[3] >= (self.requests-i)*RESERVE, 'credit')
        ready()
        reserve(root, i+1, body)
        ready()
        return settled_exchange(self, i, body, 80-(time.monotonic()-started))


def prices(page):
    rows = re.findall(r'(?<!\S)gpt-oss:120b \$(\S+) \$(\S+) \$(\S+)', page)
    check(rows == [('0.15', '0.014', '0.60')] and estimate(8192, 0, 1536) <= RESERVE, 'price')


def admit(body, i, editing, prior):
    check(0 < len(body) <= 8192, 'size')
    check(0 <= i < 6 and (i >= 3 if editing else i < 5), 'stage')
    obj = parse(body)
    check(obj['model'] == MODEL and obj['max_completion_tokens'] == 1536 and obj['stream'] is True, 'binding')
    if editing or i == 0:
        check(digest(body) == (EDIT if editing else FIRST), 'profile')
    else:
        check(comparable(obj) == comparable(prior), 'history')
    return obj


def editor_text(raw):
    # Match the host's UTF-16 response bound before decoding the proposed file.
    check(len(raw.encode('utf-16-le', 'surrogatepass')) <= 16384, 'proposal-size')
    def fields(pairs):
        obj = dict(pairs)
        check(len(obj) == len(pairs), 'proposal-duplicate-field')
        return obj

    def nonstandard(_):
        raise ResponseError('proposal-json')

    try:
        obj = json.loads(raw, object_pairs_hook=fields, parse_constant=nonstandard)
    except ResponseError:
        raise
    except (ValueError, RecursionError):
        raise ResponseError('proposal-json') from None
    check(isinstance(obj, dict), 'proposal-expected-object')
    check(obj, 'proposal-empty-object')
    check('text' in obj, 'proposal-text-missing')
    check(len(obj) == 1, 'proposal-extra-field')
    text = obj['text']
    check(isinstance(text, str), 'proposal-text-expected-string')
    check(text.strip(), 'proposal-text-blank')
    check(len(text) <= 2048 and text.count('\n') < 200, 'proposal-text-size')
    check(all(c == '\n' or ' ' <= c <= '~' for c in text), 'proposal-text-encoding')
    check(text != BEFORE, 'proposal-text-unchanged')
    check(text != AFTER.rstrip('\n'), 'proposal-text-final-newline')
    lines = text.splitlines(keepends=True)
    expected = AFTER.splitlines(keepends=True)
    check(len(lines) == len(expected), 'proposal-text-line-count')
    check(lines[0] == expected[0] and lines[2:] == expected[2:], 'proposal-text-surrounding')
    check(text == AFTER, 'proposal-text-replacement')


def proposal(raw, calls, editing):
    if editing:
        editor_text(response(raw, None))
        return None
    names = [c[1] for c in calls]
    if 'write_todo' in names:
        response(raw, None)
        return None
    options = ('write_todo',) if 'read_file' in names else ('glob', 'grep', 'read_file')
    cid, name, args = response(raw, options)
    check(cid not in [c[0] for c in calls] and name not in names, 'duplicate')
    if name == 'write_todo':
        check(type(args.get('expectedVersion')) is int and args == dict(expectedVersion=0, items=[ITEM]), 'checklist')
    if name in ('glob', 'grep'):
        check(args.get('root') == 'project' and args.get('pattern','*.md') in ('*.md','README.md','**/*.md'), 'search')
        if name == 'glob':
            check(set(args) == {'root','pattern'}, 'glob')
        else:
            check(set(args) <= {'root','pattern','text'} and args.get('text') in ('Setup','staging','Dashboard'), 'grep')
    return cid, name, args


def scripted(i):
    steps = [('glob', dict(root='project', pattern='*.md')),
             ('grep', dict(root='project', text='Setup', pattern='*.md')),
             ('read_file', dict(root='project', path='README.md')),
             ('write_todo', dict(expectedVersion=0, items=[ITEM]))]
    delta = dict(content='Checklist saved.' if i == 4 else json.dumps(dict(text=AFTER)))
    if i < 4:
        name, args = steps[i]
        delta = dict(tool_calls=[dict(index=0, id=f'call{i}', type='function',
                    function=dict(name=name, arguments=json.dumps(args)))])
    frame = dict(id='test', model=MODEL, choices=[dict(index=0, delta=delta,
                 finish_reason='tool_calls' if i < 4 else 'stop')],
                 usage=dict(prompt_tokens=400, completion_tokens=30, total_tokens=430,
                            prompt_tokens_details=dict(cached_tokens=64)))
    return ('data: '+json.dumps(frame)+'\n\ndata: [DONE]\n\n').encode()


def verify_file_call(cid, args, value):
    check(args.get('root') == 'notes' and args.get('path') == 'test.txt', 'file-scope')
    check(value.get('error') != 'conflict', 'file-conflict')
    check(value.get('error') is None and 'error' in value, 'file-tool-error')
    if cid == 'source':
        check(args == dict(root='notes',path='test.txt',limit=200), 'read-arguments')
        check(value.get('text') == BEFORE, 'read-snapshot')
        check(value.get('revision') == digest(BEFORE.encode()), 'read-revision')
    else:
        check(value.get('path') == 'test.txt', 'edit-result-scope')
        check(args.get('expectedRevision') == digest(BEFORE.encode()), 'edit-expected-revision')
        check(args == dict(root='notes',path='test.txt',oldText=BEFORE,newText=AFTER,
                           expectedRevision=digest(BEFORE.encode())), 'edit-arguments')
        check(value.get('revision') == digest(AFTER.encode()), 'edit-result-revision')


def ledger(data, qa, calls, saved=False):
    with closing(sqlite3.connect((data/'agentfletch.db').as_uri()+'?mode=ro', uri=True)) as db:
        require(not db.execute('SELECT 1 FROM QueuedInputs').fetchone())
        threads = {agent:(tid, active) for tid,agent,active in db.execute('SELECT Id,AgentId,ActiveRunId FROM Threads')}
        require(db.execute('SELECT count(*) FROM Threads').fetchone() == (2,))
        parent, idle = threads[QA+'/v1/ollama/'+MODEL]
        note, active = threads[EDITOR]
        require(parent.lower() == qa[0] and idle is None)
        rows = db.execute('SELECT ThreadId,Id,Status FROM Runs ORDER BY Position').fetchall()
        require(len(rows) == (3 if saved else 2))
        (run,) = [rid for tid,rid,status in rows if tid == parent and status == 2]
        require(run.lower().replace('-','') == qa[1])
        edit = [(rid,status) for tid,rid,status in rows if tid == note]
        require([s for _,s in edit] == ([2,2] if saved else [1]) and active == (None if saved else edit[0][0]))
        tools = db.execute('SELECT RunId,CallId,Name,Status,Result FROM ToolInvocations ORDER BY Position').fetchall()
        require(len(tools) == len(calls)+len(edit))
        require([(cid,name,s) for rid,cid,name,s,_ in tools if rid == run] == [(c,n,3) for c,n,_ in calls])
        for (rid,_), (cid,name) in zip(edit, [('source','read_file'),('save','edit_file')]):
            (result,) = [parse(text) for r,c,n,s,text in tools if (r,c,n,s) == (rid,cid,name,3)]
            require(result['Error'] is False and result['Id'] == cid and result['Name'] == name)
            value = parse(result['Text'])
            args, = db.execute('SELECT Arguments FROM ToolInvocations WHERE RunId=? AND CallId=?',(rid,cid)).fetchone()
            verify_file_call(cid, parse(args), value)
        return note.lower(), [r.lower() for r,_ in edit]


def drive(data, rx, tx, server, browser, root, meter, baseline):
    deadline = meter.deadline if meter else baseline + 520
    calls, reads, counts = [], set(), {}
    prior = qa = None
    editing = False
    def alive():
        return server.poll() is None and browser.poll() is None
    for i in range(6):
        with gate(i, 'admission'):
            body = packet(rx, 8192)
            print('stage', i+1, 'editor' if editing else 'qa', len(body), flush=True)
            prior = admit(body, i, editing, prior)
            if editing:
                note, runs = ledger(data, qa, calls)
                run, step = runs[0].replace('-',''), 2
            else:
                tid, run, _ = receipt(data, calls, True, agent_id=QA+'/v1/ollama/'+MODEL)
                require(qa in (None,(tid,run)))
                qa, step = (tid,run), i+1
            require(alive())
        begin = time.monotonic()
        if meter:
            with gate(i,'meter'):
                raw, count = meter.send(root, i, body, baseline, deadline, alive)
            baseline = time.monotonic()
        else:
            raw = scripted(i)
            count = usage(raw,len(body))
        with gate(i, 'release'):
            call = proposal(raw, calls, editing)
            counts[f'{run}-{step}.usage'] = count
            check(alive() and time.monotonic() < min(deadline,begin+80), 'late')
            if editing:
                (data/'expected-usage').write_text(json.dumps(counts))
            packet_out = memoryview(struct.pack('!I',len(raw))+raw)
            while packet_out:
                packet_out = packet_out[os.write(tx,packet_out):]
        with gate(i, 'receipt'):
            if editing:
                require(browser.wait(timeout=25) == 0 and not select.select([rx],[],[],0)[0])
                require({p.name:parse(p.read_bytes()) for p in data.glob('*.usage')} == counts)
                require(ledger(data,qa,calls,True) == (note,parse((data/'ids').read_bytes())[2:]))
                require(parse((data/'ids').read_bytes())[:2] == [qa[0],note])
                return qa,calls
            require(select.select([rx],[],[],18)[0])
            if call:
                calls.append(call)
                tid, saved_run, text = receipt(data,calls,True,agent_id=QA+'/v1/ollama/'+MODEL)
                require((tid,saved_run) == qa)
                extend(prior,call,text,reads,files=FILES)
            else:
                editing = True
            require({p.name:parse(p.read_bytes()) for p in data.glob('*.usage')} == counts)
    raise ValueError()


def exercise(data, build, root, meter):
    if meter:
        remaining = meter.deadline-time.monotonic()
        check(remaining >= 480, 'preflight-time')
        signal.setitimer(signal.ITIMER_REAL, remaining)
    env = {k:os.environ[k] for k in ('PATH','HOME','DOTNET_ROOT') if k in os.environ}
    settings = dict(AGENTFLETCH_PERSONAL='1', AGENTFLETCH_WORKSPACE='handbook', AGENTFLETCH_EDITOR='qa',
                    AGENTFLETCH_EDITOR_FILES='test.txt', OLLAMA_API_KEY='fixture-ollama-secret')
    (data/'agents.json').write_text(json.dumps(dict(version=1,workspace='handbook',
        agents=[dict(name='QA Lead',skill='test-plan-v1')])))
    folder = data/'edits'/'qa'
    folder.parent.mkdir(mode=0o700)
    folder.mkdir(mode=0o700)
    note = folder/'test.txt'
    note.write_text(BEFORE)
    note.chmod(0o600)
    with socket.socket() as sock:
        sock.bind(('127.0.0.1',0))
        port = sock.getsockname()[1]
    host = ['dotnet',build/'ProviderFixture/ProviderFixture.dll',data,str(port)]
    ui = [sys.executable,Path(__file__).resolve(),'--browser','https://localhost:'+str(port)]
    rx,output = os.pipe()
    incoming,tx = os.pipe()
    try:
        with process(host+['--workspace-edit-pipe',str(output),str(incoming)],env|settings,data,(output,incoming)) as server:
            start(server,port)
            if meter:
                meter.ready()
                print('catalog, stable credit and ledger verified', flush=True)
            baseline = time.monotonic()
            with process(ui,env,data) as browser:
                qa,calls = drive(data,rx,tx,server,browser,root,meter,baseline)
    finally:
        os.close(rx)
        os.close(tx)
    stamp = stored_file(note)
    prior = ledger(data,qa,calls,True)
    with process(host,env|settings,data) as server:
        start(server,port)
        with process(ui+['reopen'],env,data) as browser:
            require(browser.wait(timeout=25)==0)
        require(not (data/'dispatches').exists() and ledger(data,qa,calls,True) == prior)
        stored_file(note, stamp)
    print('verified',len(calls)+2,'exchanges, checklist, owner decision, receipt, restart, seconds',
          round(time.monotonic()-baseline,3),flush=True)


def stored_file(note, stamp=None):
    check(note.read_bytes() == AFTER.encode(), 'saved-file-bytes' if stamp is None else 'reopened-file-bytes')
    current = note.stat()
    if stamp is not None:
        check(current.st_ino == stamp.st_ino and current.st_mtime_ns == stamp.st_mtime_ns, 'reopened-file-stamp')
    return current


def confirm(proposal, expected, current):
    check(proposal.get('status') == 'pending', 'approval-status')
    check(proposal.get('digest') == expected, 'approval-digest')
    check(current == BEFORE.encode(), 'stale-note')


def browser(origin, reopen=None):
    from playwright.sync_api import sync_playwright, expect
    from browser import editor, button, state, snapshot
    require(re.fullmatch(r'https://localhost:[0-9]{1,5}', origin))
    require(__debug__ and not {'OLLAMA_API_KEY','OPENROUTER_API_KEY'}.intersection(os.environ))
    with sync_playwright() as driver:
        client = driver.chromium.launch(executable_path='/usr/bin/chromium')
        page = client.new_page(ignore_https_errors=True)
        page.route('**/*', lambda r: r.continue_() if r.request.url.startswith(origin+'/') else r.abort())
        page.goto(origin)
        page.get_by_label('Pairing code').fill(Path('pairing.txt').read_text().strip())
        page.get_by_label('Pairing code').press('Enter')
        state(page,'Ready')

        def send(agent, prompt, timeout):
            page.get_by_label('Agent',exact=True).select_option(agent)
            editor(page).fill(prompt)
            button(page,'Send').click()
            expect(page.locator('article.user')).to_have_text(prompt,timeout=15000)
            expect(page.get_by_role('status')).to_have_text('Ready',timeout=timeout)
            require(snapshot(page)['status']=='Completed')
            return page.url.split('/')[-1]

        ids = Path('ids')
        if reopen:
            qa, note, draft_run, save_run = parse(ids.read_bytes())
            page.goto(origin+'/t/'+qa)
            state(page,'Ready')
        else:
            qa = send(QA,PROMPT,450000)
        checklist = snapshot(page)['checklist']
        require(checklist == dict(version=1,items=[ITEM]))
        fact = checklist['items'][0]['title'].split(' → ')[1]
        brief = f'Replace line 2 with {fact} exactly. Keep all other lines and the final newline.'
        require(brief == BRIEF)
        if reopen:
            page.goto(origin+'/t/'+note)
            state(page,'Ready')
        else:
            button(page,'＋ New chat').click()
            note = send(EDITOR,'Edit test.txt '+brief,90000)
        page.set_viewport_size({'width':320,'height':740})
        panel = page.get_by_role('dialog')
        with page.expect_response('**/file-review') as review:
            button(page,'Review change').click()
        proposal = review.value.json()
        check(proposal.get('path')=='test.txt' and proposal.get('operation')=='Edit', 'review-scope')
        check(proposal.get('before')==BEFORE, 'review-snapshot')
        check(proposal.get('after')==AFTER, 'review-proposal')
        if not reopen:
            draft_run = proposal['run']
        expected = dict(Thread=note,Run=draft_run,Agent=EDITOR,
                        Request=dict(Operation='Edit',Path='test.txt',Brief=brief),Before=BEFORE,After=AFTER)
        # System.Text.Json uses uppercase hex for the middle dots in the fixed agent label.
        approval = digest(json.dumps(expected,separators=(',',':')).replace(r'\u00b7',r'\u00B7').encode())
        check(proposal.get('digest')==approval, 'approval-digest')
        check(proposal.get('run')==draft_run, 'review-run')
        expect(panel).to_contain_text(approval)
        require(panel.get_by_label('Original').text_content()==BEFORE and panel.get_by_label('Proposed').text_content()==AFTER)
        if not reopen:
            confirm(proposal, approval, Path('edits/qa/test.txt').read_bytes())
            require({p.name:parse(p.read_bytes()) for p in Path('.').glob('*.usage')} ==
                    parse(Path('expected-usage').read_bytes()))
            def drop(route):
                result = route.fetch(max_redirects=0)
                require(result.ok and result.json()['status']=='saved')
                route.abort()
            page.route('**/file-decision', drop, times=1)
            button(page,'Approve and save test.txt').click()
            expect(panel).to_contain_text('Decision unconfirmed',timeout=15000)
            with page.expect_response('**/file-review') as saved:
                button(page,'Check saved decision').click()
            proposal = saved.value.json()
            save_run = proposal['receipt']['run']
            ids.write_text(json.dumps([qa,note,draft_run,save_run]))
        expect(panel).to_contain_text('Historical receipt')
        expect(panel).to_contain_text(save_run)
        require(proposal['digest']==approval and proposal['status']=='saved' and
                proposal['receipt']==dict(run=save_run,call='save',tool='edit_file',revision=digest(AFTER.encode())))
        client.close()


if __name__ == '__main__':
    if sys.argv[1:2]==['--browser']:
        try:
            browser(*sys.argv[2:])
        except Exception as exc:
            codes = ('review-scope','review-snapshot','review-proposal','review-run',
                     'approval-status','approval-digest','stale-note')
            code = exc.args[0] if isinstance(exc, ResponseError) and exc.args[0] in codes else 'browser-check'
            Path('browser-stop').write_text(code)
            sys.exit(1)
    else:
        try:
            require(len(sys.argv) == (4 if sys.argv[1] == '--live-once' else 3))
            manifest = sys.argv[3] if len(sys.argv)==4 else None
            run_case(sys.argv[1], sys.argv[2], manifest, FIRST, FILES, Stages, exercise)
        except Exception as exc:
            print('Stopped',*(exc.args if isinstance(exc,ResponseError) else [type(exc).__name__]))
            sys.exit(1)
