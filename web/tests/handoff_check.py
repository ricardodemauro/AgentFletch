"""Shared paired review transport. The same-thread scenario has four exchanges in three runs."""
from contextlib import closing, contextmanager
import json
import os
from pathlib import Path
import re
import signal
import socket
import sqlite3
import struct
import sys
import time

from functional import MODEL, digest, process, require
from functional_meter import DEEPSEEK, COMPLETION, Meter, RESERVE, ResponseError, check, exchange, parse
from reopen import frames, usage
from workspace_check import receive, reserve, run_case, start

FIRST = 'd4d8f23712dcfbdea1a109f93f9dcf103de4d0fb424b23c7ffd58a2fcbaeb140'
# Full request except messages after the system instruction.
CHILD = '316b9fb219e449ff3982520721b64ad0672cc93629e20d08a5e1acbba5d35da7'
RETURNED = '105e31867e6b1d03ac16e7a45f4ffdb52d4aab625406ffb093338c1c69ca4607'
HASHES = {
    MODEL: (FIRST, CHILD, RETURNED),
    DEEPSEEK: ('7c388258aa930df036cf1d41c8dfdf3c690d026149211854238162bf876633b6',
               'e995b95cc883c6c195289e7bd2a0c23ea681b1345ea98fd6736e0c96544eaa45',
               '66632a076e4844aa7f444a786ac82020b16c4c5ff0241d6334aa174081a2d50e'),
}
FILES = {'README.md': 'Setup\nCheck the staging build\nRequirement\nDashboard opens'}
LEAD = 'qa-ho1:handbook:QA Lead:Analyst'
OWNERS = [LEAD, 'Analyst', LEAD]
POSITIONS = [(0, 1), (1, 1), (1, 2), (2, 1)]
TOOLS = ['transfer_to_agent', 'read_file', 'return_to_agent']


class HandoffMeter(Meter):
    requests = 4
    limit = requests * RESERVE


class DeepSeekMeter(HandoffMeter):
    model = DEEPSEEK

    def __init__(self, proxy):
        super().__init__(proxy)
        self.utc = time.gmtime()

    def verify_plan(self, plan):
        super().verify_plan(plan)
        check(plan['utc_hour'] == time.strftime('%Y-%m-%dT%H:00:00Z', self.utc), 'manifest-hour')

    def check_hour(self):
        # Freeze the account window too, even if two hours have identical prices.
        check(time.gmtime()[:4] == self.utc[:4], 'hour-changed')

    def read(self):
        self.check_hour()
        value = super().read()
        self.check_hour()
        return value


def admit(body, first, calls, read, model):
    check(0 < len(body) <= 8192, 'request-size')
    check(len(calls) < 4, 'request-count')
    obj = parse(body)
    check(model in HASHES, 'model-allowlist')
    check(obj['model'] == model, 'request-model')
    initial, child, returned = HASHES[model]
    if not calls:
        check(digest(body) == initial, 'initial-payload')
        return obj['messages'][1:]
    returning = len(calls) == 3
    messages = obj['messages']
    envelope = obj | dict(messages=messages[:1])
    check(digest(json.dumps(envelope, sort_keys=True).encode()) == (returned if returning else child), 'system-or-schema')
    expected = list(first) if returning else []

    def pair(index, text):
        cid, name, args = calls[index]
        fn = dict(name=name, arguments=args)
        expected.extend([dict(role='assistant', tool_calls=[dict(type='function', id=cid, function=fn)]),
                         dict(role='tool', tool_call_id=cid, content=text)])

    if returning:
        pair(0, 'Prior file result omitted. Read again if needed.')
    prefix = 'Return brief\n' if returning else 'Handoff brief\n'
    brief = messages[len(expected)+1]
    check(brief['content'].startswith(prefix), 'history-label')
    brief['content'] = parse(brief['content'][len(prefix):])
    expected.append(dict(role='user', content=calls[2 if returning else 0][2]['brief']))
    if len(calls) == 2:
        pair(1, read)
    for message in messages[1:]:
        for call in message.get('tool_calls', []):
            fn = call['function']
            fn['arguments'] = parse(fn['arguments'])
    history(messages[1:], expected)
    return first


BRIEF_FIELDS = ('objective', 'relevantContext', 'priorDecisions', 'constraints', 'expectedResult')


class BriefError(ValueError):
    """Only fixed field names and reasons may reach the controller output."""


@contextmanager
def gate(index, stage):
    """Only controlled guard exceptions carry publishable arguments."""
    try:
        yield
    except Exception as exc:
        detail = exc.args if isinstance(exc, (BriefError, ResponseError)) else (
            'timeout' if isinstance(exc, TimeoutError) else 'failed',)
        raise ResponseError('exchange', index+1, stage, *detail) from None


def validate_brief(args):
    if 'brief' not in args:
        raise BriefError('brief', 'missing')
    brief = args['brief']
    if not isinstance(brief, dict):
        raise BriefError('brief', 'null' if brief is None else 'non-object')
    for field in BRIEF_FIELDS:
        if field not in brief:
            raise BriefError(field, 'missing')
        value = brief[field]
        if value is None:
            raise BriefError(field, 'null')
        if not isinstance(value, str):
            raise BriefError(field, 'non-string')
        if not value.strip():
            raise BriefError(field, 'blank')
    if set(brief).difference(BRIEF_FIELDS):
        raise BriefError('brief', 'unexpected-field')


def response(raw, expected):
    chunks = frames(raw)
    stream = chunks[0].get('id')
    parts, text, finish = [], [], None
    saw_empty = False
    for chunk in chunks:
        check(isinstance(stream, str), 'stream-id-type')
        check(stream.strip(), 'stream-id-empty')
        check(chunk.get('id') == stream, 'stream-id')
        check('provider' not in chunk, 'unexpected-provider')
        choices = chunk.get('choices')
        if choices == [] and finish is not None and 'usage' in chunk:
            continue
        check(isinstance(choices, list), 'choice-count-type')
        check(len(choices) == 1, 'choice-count')
        choice = choices[0]
        check(isinstance(choice, dict), 'choice-invalid-type')
        check('error' not in choice, 'choice-invalid')
        check(type(choice.get('index')) is int, 'choice-index-type')
        check(choice['index'] == 0, 'choice-index')
        reason = choice.get('finish_reason')
        check(finish is None, 'duplicate-finish' if reason is not None else 'after-finish')
        check(chunk.get('usage') is None or reason is not None, 'early-usage')
        delta = choice.get('delta')
        check(isinstance(delta, dict), 'delta-invalid-type')
        check('function_call' not in delta, 'delta-invalid')
        check(delta.get('role', 'assistant') == 'assistant', 'delta-role')
        content = delta.get('content')
        check(content is None or isinstance(content, str), 'content-type')
        if content:
            text.append(content)
        if 'tool_calls' in delta:
            calls = delta['tool_calls']
            check(isinstance(calls, list), 'call-count-type')
            check(len(calls) <= 1, 'multiple-calls')
            saw_empty |= not calls
            parts.extend(calls)
        finish = reason

    # Match the web adapter's aggregate UTF-16 limit. Only the call goes into history.
    if parts:
        try:
            size = len(''.join(text).encode('utf-16-le')) // 2
        except UnicodeError:
            raise ResponseError('tool-text-encoding') from None
        check(size <= 1024, 'tool-text-limit')
    check(finish is not None, 'finish-missing')
    check(finish != '', 'finish-empty')
    check(finish != 'length', 'finish-length')
    check(finish in ('tool_calls', 'stop'), 'finish-other')
    if not parts and (finish == 'tool_calls' or (saw_empty and not any(t.strip() for t in text))):
        raise ResponseError('empty-call')
    if expected is None:
        check(not parts, 'report-tool')
        check(finish == 'stop', 'report-finish-tool-calls')
        check(any(t.strip() for t in text), 'empty-report')
        return ''.join(text)
    check(parts, 'no-call-stop' if finish == 'stop' else 'no-call-tool-calls')
    check(finish == 'tool_calls', 'call-finish-stop')
    fragments = []
    for n, part in enumerate(parts):
        check(isinstance(part, dict), 'call-shape-type')
        check(set(part) <= {'index','id','type','function'}, 'call-shape')
        check(type(part.get('index')) is int, 'call-index-type')
        check(part['index'] == 0, 'call-index')
        fn = part.get('function')
        check(isinstance(fn, dict), 'function-shape-type')
        check(set(fn) <= {'name','arguments'}, 'function-shape')
        check(part.get('type', 'function' if n else None) == 'function', 'call-type')
        check(not n or 'id' not in part, 'repeated-identity')
        check(not n or 'name' not in fn, 'repeated-name')
        fragment = fn.get('arguments', '')
        check(isinstance(fragment, str), 'argument-fragment')
        fragments.append(fragment)
    cid, name = parts[0].get('id'), parts[0]['function'].get('name')
    check(isinstance(cid, str), 'call-id-type')
    check(re.fullmatch('[a-zA-Z0-9_-]{1,128}', cid), 'call-id')
    if isinstance(expected, tuple):
        # Hybrid alternatives are exact wire names. Only fixed categories may escape.
        check(isinstance(name, str) and name, 'malformed-name')
        if name not in expected:
            check(name != 'call_tool', 'undisclosed-proxy')
            check(name not in ('list_skills','load_skill','read_file'), 'out-of-sequence')
            check(name not in ('delegate_task','detach_task','ask_parent','answer_child','list_agents'), 'native-bypass')
            raise ResponseError('unknown-tool')
    else:
        check(name == expected, 'unexpected-tool')
    try:
        args = parse(''.join(fragments))
    except (ValueError, RecursionError):
        raise ResponseError('argument-json') from None
    check(isinstance(args, dict), 'argument-object')
    if name == 'read_file':
        check(set(args) <= {'root','path','offset','limit'}, 'read-fields')
        check(args.get('root') == 'project', 'read-root')
        check(args.get('path') == 'README.md', 'read-path')
        offset, limit = args.get('offset', 1), args.get('limit', 4)
        check(type(offset) is int, 'read-offset-type')
        check(offset == 1, 'read-offset')
        check(type(limit) is int, 'read-limit-type')
        check(4 <= limit <= 200, 'read-limit')
    return cid, name, args


def proposal(raw, index):
    result = response(raw, TOOLS[index] if index < 3 else None)
    if index == 3:
        return None
    cid, name, args = result
    if index != 1:
        validate_brief(args)
        if index == 0:
            check(set(args) <= {'targetId','brief','historyExchanges'}, 'transfer-fields')
            check(args.get('targetId') == 'Analyst', 'transfer-target')
            count = args.get('historyExchanges', 0)
            check(type(count) is int, 'transfer-history-type')
            check(count == 0, 'transfer-history')
        else:
            check(set(args) == {'brief'}, 'return-fields')
    return cid, name, args


def fields(actual, expected, group, labels):
    """Only caller-defined schema labels may enter diagnostics."""
    names = labels.split()
    check(len(actual) == len(expected) == len(names), group+'-shape')
    for value, wanted, name in zip(actual, expected, names, strict=True):
        check(value == wanted and json.dumps(value,sort_keys=True) == json.dumps(wanted,sort_keys=True),
              group+'-'+name)


def records(actual, expected, group, labels):
    check(len(actual) == len(expected), group+'-count')
    for row, wanted in zip(actual, expected, strict=True):
        fields(row, wanted, group, labels)


def history(actual, expected):
    check(len(actual) == len(expected), 'history-count')
    for message, wanted in zip(actual, expected, strict=True):
        check(message.get('role') == wanted['role'], 'history-role')
        check(json.dumps(message,sort_keys=True) == json.dumps(wanted,sort_keys=True),
              'history-'+wanted['role'])


def inspect(db, index, calls, prior):
    active = index < 4
    pos = POSITIONS[min(index, 3)][0]
    (thread, owner, current, root), = db.execute('SELECT Id,AgentId,ActiveRunId,RootId FROM Threads')
    runs = db.execute('SELECT Id,ThreadId,Position,ContinuationOf,Status,ModelCalls,ToolCalls FROM Runs ORDER BY Position').fetchall()
    ids = [row[0] for row in runs]
    check(len(set(ids)) == len(ids) == pos+1, 'run-count')
    check((thread, ids[:len(prior[1])]) == (prior[0] or thread, prior[1]), 'run-lineage')
    check(owner == OWNERS[pos], 'owner')
    check(root == LEAD, 'root')
    check(current == (ids[-1] if active else None), 'active-run')
    for i, row in enumerate(runs):
        running = active and pos == i
        fields(row[1:5], (thread, i, ids[i-1] if i else None, 1 if running else 2),
                'run', 'thread position continuation status')
        if not running:
            fields(row[5:], [(1,1),(2,2),(1,0)][i],
                    'run', 'models tools')
    for table in ('Tasks','QueuedInputs'):
        check(not db.execute('SELECT 1 FROM '+table).fetchone(), 'unexpected-'+table)
    changes = db.execute('SELECT ThreadId,RunId,CallId,FromId,ToId,IsReturn,Ordinals FROM Handoffs ORDER BY IsReturn').fetchall()
    records(changes, [(thread, ids[i], calls[2*i][0], OWNERS[i], OWNERS[i+1], i, '[]') for i in range(pos)],
            'handoff', 'thread run call from to return history')
    rows = db.execute('''SELECT t.RunId,t.Position,t.CallId,t.Name,t.Arguments,t.Status,t.Result FROM ToolInvocations t
                         LEFT JOIN Runs r ON r.Id=t.RunId ORDER BY r.Position,t.Position''').fetchall()
    check(len(rows) == len(calls) == min(index,3), 'tool-count')
    read = None
    for i, (row, call) in enumerate(zip(rows, calls, strict=True)):
        run, number = POSITIONS[i]
        cid, name, args = call
        fields(row[:4], (ids[run], number-1, cid, name), 'tool', 'run position call name')
        check(row[5] == 3, 'tool-status')
        check(parse(row[4]) == args, 'tool-arguments')
        result = parse(row[6])
        check(result['Id']==cid, 'result-call')
        check(result['Name']==name, 'result-tool')
        check(result['Error'] is False, 'result-error')
        if i == 1:
            read = result['Text']
            content = FILES['README.md']
            expected = [dict(number=n, text=line) for n,line in enumerate(content.splitlines(True),1)]
            check(parse(read) == dict(error=None, lines=expected, totalLines=4, returned=4, bytes=len(content),
                                        revision=digest(content.encode()), nextOffset=None), 'read-result')
        else:
            check(parse(result['Text']) == {'requested':True}, 'transition-result')
    return (thread, ids), read


def checkpoint(data, index, calls, prior, counts):
    with closing(sqlite3.connect((data/'agentfletch.db').as_uri()+'?mode=ro', uri=True)) as db:
        db.execute('BEGIN')
        state, read = inspect(db, index, calls, prior)
    files = {p.name:parse(p.read_bytes()) for p in data.glob('*.usage')}
    expected = {state[1][run].lower().replace('-','')+f'-{number}.usage':count
                for (run,number),count in zip(POSITIONS[:index], counts, strict=True)}
    check(files == expected, 'usage-receipts')
    return state, read


def packet(fd, maximum):
    size, = struct.unpack('!I', receive(fd,4))
    check(0 < size <= maximum, 'packet-size')
    return receive(fd,size)


def paid(root, meter, index, body, checked, deadline, alive, release_by=None):
    # In a six-exchange review the fourth and fifth calls share one 90s run.
    seconds = 40 if meter.requests == 6 and index in (3,4) else 80

    def ready():
        if meter.model == DEEPSEEK:
            meter.check_hour()
        now = time.monotonic()
        check(alive(), 'process-exited')
        check(time.gmtime().tm_min < 55, 'hour-window')
        if meter.requests == 6:
            check(release_by is not None and release_by-now >= seconds, 'run-time-remaining')
        check(now-checked < 20, 'stale-snapshot')
        check(0 <= index < meter.requests, 'request-count')
        check(deadline-now >= (meter.requests-index)*80, 'remaining-time')
        check(meter.before[3] >= (meter.requests-index)*RESERVE, 'remaining-credit')
        check((index+1)*RESERVE <= meter.limit, 'reservation-limit')
        check(meter.spent <= index*RESERVE, 'prior-spend')
    with gate(index, 'reservation'):
        ready()
        reserve(root,index+1,body)
        ready()
    return settled_exchange(meter, index, body, seconds)


def settled_exchange(meter, index, body, seconds):
    # The controller's outer alarm remains armed. Bound even slow trickles.
    outer = signal.setitimer(signal.ITIMER_REAL,seconds)[0]
    start_time = time.monotonic()
    with gate(index, 'deadline'):
        check(outer >= 80, 'outer-deadline')
    with gate(index, 'transport-unsettled'):
        raw = exchange(meter.proxy, COMPLETION, body)
    received = time.monotonic()
    with gate(index, 'usage-unsettled'):
        count = usage(raw,len(body),os.environ['OLLAMA_API_KEY'],model=meter.model)
    with gate(index, 'settlement-unconfirmed'):
        meter.settle((count['Input'],count['Cached'],count['Output']))
    print('exchange', index+1, 'buffered_s', round(received-start_time, 3),
          'usage_settlement_s', round(time.monotonic()-received, 3), flush=True)
    elapsed = time.monotonic()-start_time
    with gate(index, 'deadline'):
        check(elapsed < seconds, 'exchange-deadline')
    signal.setitimer(signal.ITIMER_REAL, outer-elapsed)
    return raw, count


def negative(check, *args):
    try:
        check(*args)
    except ValueError:
        return
    raise AssertionError("Corrupt handoff admitted")


def corruptions(data, prior, calls, first, body, read, model):
    # Exercise real captured history and journal shapes. Mutate only an in-memory copy.
    require(calls[0][0] == calls[2][0])
    request = parse(body)
    request['messages'].append(dict(role='tool',tool_call_id=calls[1][0],content=read))
    negative(admit,json.dumps(request).encode(),first,calls,read,model)
    with closing(sqlite3.connect(':memory:')) as db:
        with closing(sqlite3.connect((data/'agentfletch.db').as_uri()+'?mode=ro', uri=True)) as source:
            source.backup(db)
        inspect(db,4,calls,prior)
        for mutation in ("UPDATE Threads SET AgentId='Analyst'",
                         "UPDATE Handoffs SET CallId='wrong' WHERE IsReturn=1",
                         "UPDATE Runs SET ContinuationOf=NULL WHERE Position=2",
                         "UPDATE ToolInvocations SET Status=1 WHERE Name='return_to_agent'"):
            require(db.execute(mutation).rowcount == 1)
            negative(inspect,db,4,calls,prior)
            db.rollback()


def drive(data, rx, tx, host, browser, root, meter, checked, model, linked=None):
    positions = linked.POSITIONS if linked else POSITIONS
    verify = linked.checkpoint if linked else checkpoint
    total = len(positions)
    if meter:
        check(meter.requests == total, 'meter-count')
        check(meter.limit == total*RESERVE, 'meter-limit')
    check(meter is None or meter.model == model, 'meter-model')
    prior, calls, counts, first = (None, []), [], [], None
    deadline = checked+total*80+40

    def alive():
        return host.poll() is None and browser.poll() is None

    for index, (run,number) in enumerate(positions):
        with gate(max(0,index-1), 'await-next-request' if index else 'initial-request'):
            body = packet(rx,8192)
        if number == 1:
            run_started = time.monotonic()
        with gate(max(0,index-1), 'checkpoint'):
            prior, read = verify(data,index,calls,prior,counts)
        with gate(index, 'request'):
            if linked:
                linked.admit(body,index,calls,prior,read)
            else:
                first = admit(body,first,calls,read,model)
            check(alive(), 'process-exited')
            check(deadline-time.monotonic() >= (total-index)*80, 'remaining-time')
        if meter:
            raw, count = paid(root,meter,index,body,checked,deadline,alive,
                              prior.release_by if linked else None)
            checked = time.monotonic()
        else:
            with gate(index, 'offline-usage'):
                raw = packet(rx,1048576)
                count = usage(raw,len(body),model=model)
        with gate(index, 'settled-response' if meter else 'offline-response'):
            if meter and model == DEEPSEEK:
                meter.check_hour()
            call = linked.proposal(raw,index,prior) if linked else proposal(raw,index)
            if linked and isinstance(call,str):
                prior = prior._replace(reports=prior.reports+(call,))
                call = None
        if call:
            calls.append(call)
        counts.append(count)
        print('exchange',index+1,'run',run,'local',number,'bytes',len(body),
              'run-pipe-seconds',round(time.monotonic()-run_started,3),
              'proposal',call[1] if call else 'report',flush=True)
        with gate(index, 'release'):
            check(alive(), 'process-exited')
            check(time.monotonic() < deadline, 'deadline')
            if linked:
                check(time.monotonic() < prior.release_by, 'late-response')
            reply = memoryview(struct.pack('!I',len(raw))+raw)
            while reply:
                reply = reply[os.write(tx,reply):]
    with gate(total-1, 'panel'):
        check(browser.wait(timeout=20)==0, 'browser-status')
    with gate(total-1, 'checkpoint'):
        verify(data,total,calls,prior,counts)
        if linked:
            thread, view = parse((data/'ui.json').read_bytes())
            check(thread == prior.parent.lower(), 'panel-parent')
            linked.panel(view, prior)
    if not meter:
        if linked:
            linked.corruptions(data,prior,calls,body)
        else:
            corruptions(data,prior,calls,first,body,read,model)
    return prior,calls,counts


def exercise(data, build, root, meter, model, linked=None):
    edge = linked.EDGE if linked else 'handoff'
    total = len(linked.POSITIONS if linked else POSITIONS)
    env = {k:os.environ[k] for k in ('PATH','HOME','DOTNET_ROOT') if k in os.environ}
    if model == DEEPSEEK:
        env['TEST_DEEPSEEK'] = '1'
    if linked:
        check(model == DEEPSEEK, 'linked-model')
        env['TEST_REVIEW'] = edge
    settings = dict(AGENTFLETCH_PERSONAL='1', AGENTFLETCH_WORKSPACE='handbook', OLLAMA_API_KEY='fixture-ollama-secret')
    if linked and linked.METER.policy:
        settings['AGENTFLETCH_REVIEW_BUDGET'] = linked.METER.policy
    (data/'agents.json').write_text(json.dumps(dict(version=2,workspace='handbook',
        agents=[dict(name='QA Lead',skills=['test-plan-v1']),dict(name='Analyst',skills=['project-brief-v1'])],
        **{edge:dict(parent='QA Lead',child='Analyst',workspace='handbook')})))
    with socket.socket() as sock:
        sock.bind(('127.0.0.1',0))
        port = sock.getsockname()[1]
    host = ['dotnet',build/'ProviderFixture/ProviderFixture.dll',data,str(port)]
    ui = [sys.executable,Path(__file__).resolve().with_name('handoff_ui.py'),'https://localhost:'+str(port)]
    rx,output = os.pipe()
    incoming,tx = os.pipe()
    mode = '--'+edge+('-pipe' if meter else '-offline')
    try:
        with process(host+[mode,str(output),str(incoming)],env|settings,data,(output,incoming)) as server:
            start(server,port)
            if meter:
                meter.ready()
            checked = time.monotonic()
            with process(ui,env,data) as browser:
                prior,calls,counts = drive(data,rx,tx,server,browser,root,meter,checked,model,linked)
    finally:
        os.close(rx)
        os.close(tx)
    # Reopen under the same frozen direct-control configuration. Only Offline
    # can run here. The current hybrid host opens old bindings read-only,
    # covered separately by the published profile upgrade check.
    host = host + ['--prior-reviews']
    thread = prior[0].lower()
    log = data/'dispatches'
    before = log.read_bytes() if log.exists() else b''
    check(before == (b'' if meter else b'Ollama\n'*total), 'fixture-dispatch-count')
    if linked and linked.METER.policy and not meter:
        # Restart without the opt-in. An authenticated owner cannot attach the
        # extended root under the standard budget, including worker recovery.
        standard = {k:v for k,v in settings.items() if k != 'AGENTFLETCH_REVIEW_BUDGET'}
        with gate(total-1,'policy-drift'), process(host,env|standard,data) as server:
            start(server,port)
            with process(ui+[thread,'denied'],env,data) as browser:
                check(browser.wait(timeout=30)==0, 'budget-rebinding')
    with gate(total-1, 'reopen'), process(host,env|settings,data) as server:
        start(server,port)
        with process(ui+[thread],env,data) as browser:
            check(browser.wait(timeout=40)==0, 'browser-status')
        verify = linked.checkpoint if linked else checkpoint
        verify(data,total,calls,prior,counts)
        check((log.read_bytes() if log.exists() else b'') == before, 'unexpected-dispatch')
        tid,view = parse((data/'ui.json').read_bytes())
        check(tid == thread, 'thread-changed')
        if linked:
            linked.panel(view, prior)
        answer = view['steps'][-1]['result']
        check(len(answer)<=4096, 'report-size')
        check(not meter or os.environ['OLLAMA_API_KEY'] not in answer, 'reflection')
        if meter and model == DEEPSEEK:
            meter.check_hour()
        print('Verified restart. Raw report withheld.')


if __name__ == '__main__':
    try:
        mode, directory, *rest = sys.argv[1:]
        require(mode in ('--offline','--live-once','--deepseek-offline','--deepseek-live-once'))
        selected = DEEPSEEK if mode.startswith('--deepseek-') else MODEL
        mode = mode.replace('--deepseek-', '--')
        require(len(rest) == int(mode=='--live-once'))
        meter_type = DeepSeekMeter if selected == DEEPSEEK else HandoffMeter
        run_case(mode,directory,rest[0] if rest else None,HASHES[selected][0],FILES,meter_type,
                 lambda data,build,root,meter: exercise(data,build,root,meter,selected))
    except (BriefError, ResponseError) as exc:
        print('Stopped', type(exc).__name__, *exc.args)
        sys.exit(1)
    except Exception:
        print('Stopped', 'controller-failed')
        sys.exit(1)
