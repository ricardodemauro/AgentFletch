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

FIRST = 'd60f5cea76ef5ff87ee493915dc0213089a14a0eac131b4713c43fd007ca0cab'
# Full request except messages after the system instruction.
CHILD = '7f1bcdedff4da231228bb1d50361a107ecfe39af8618c93eb3d07e6f8850c249'
RETURNED = '6d8aa2f8601bea2c226d78bf6cdfd1b0dca13983c6b28a4861b6a45cb8effd1c'
HASHES = {
    MODEL: (FIRST, CHILD, RETURNED),
    DEEPSEEK: ('d7f2affcf7f47eab8b927763346a7015141ebfade82000ebbac1294ffead92d5',
               'ba4a16222f152a40d7ecc20431e554db9482a7233eafd464ecd57335a8ddbe9c',
               'b3d755dc6f6b94c88399113f64e162a57b15b6842d051d55d6eaee42ed310d1d'),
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
        require(plan['utc_hour'] == time.strftime('%Y-%m-%dT%H:00:00Z', self.utc))

    def check_hour(self):
        # Freeze the account window too, even if two hours have identical prices.
        require(time.gmtime()[:4] == self.utc[:4])

    def read(self):
        self.check_hour()
        value = super().read()
        self.check_hour()
        return value


def admit(body, first, calls, read, model):
    require(0 < len(body) <= 8192 and len(calls) < 4)
    obj = parse(body)
    require(model in HASHES and obj['model'] == model)
    initial, child, returned = HASHES[model]
    if not calls:
        require(digest(body) == initial)
        return obj['messages'][1:]
    returning = len(calls) == 3
    messages = obj['messages']
    envelope = obj | dict(messages=messages[:1])
    require(digest(json.dumps(envelope, sort_keys=True).encode()) == (returned if returning else child))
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
    require(brief['content'].startswith(prefix))
    brief['content'] = parse(brief['content'][len(prefix):])
    expected.append(dict(role='user', content=calls[2 if returning else 0][2]['brief']))
    if len(calls) == 2:
        pair(1, read)
    for message in messages[1:]:
        for call in message.get('tool_calls', []):
            fn = call['function']
            fn['arguments'] = parse(fn['arguments'])
    require(json.dumps(messages[1:], sort_keys=True) == json.dumps(expected, sort_keys=True))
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
    for chunk in chunks:
        check(isinstance(stream, str) and stream.strip() and chunk.get('id') == stream, 'stream-id')
        check('provider' not in chunk, 'unexpected-provider')
        choices = chunk.get('choices')
        if choices == [] and finish is not None and 'usage' in chunk:
            continue
        check(isinstance(choices, list) and len(choices) == 1, 'choice-count')
        choice = choices[0]
        check(isinstance(choice, dict) and 'error' not in choice, 'choice-invalid')
        check(type(choice.get('index')) is int and choice['index'] == 0, 'choice-index')
        reason = choice.get('finish_reason')
        check(finish is None, 'duplicate-finish' if reason is not None else 'after-finish')
        check(chunk.get('usage') is None or reason is not None, 'early-usage')
        delta = choice.get('delta')
        check(isinstance(delta, dict) and 'function_call' not in delta, 'delta-invalid')
        check(delta.get('role', 'assistant') == 'assistant', 'delta-role')
        content = delta.get('content')
        check(content is None or isinstance(content, str), 'content-type')
        if content:
            text.append(content)
        if 'tool_calls' in delta:
            calls = delta['tool_calls']
            check(isinstance(calls, list) and len(calls) == 1, 'call-count')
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
    if expected is None:
        check(not parts, 'report-tool')
        check(finish == 'stop', 'report-finish-tool-calls')
        check(any(t.strip() for t in text), 'empty-report')
        return ''.join(text)
    check(parts, 'no-call-stop' if finish == 'stop' else 'no-call-tool-calls')
    check(finish == 'tool_calls', 'call-finish-stop')
    fragments = []
    for n, part in enumerate(parts):
        check(isinstance(part, dict) and set(part) <= {'index','id','type','function'}, 'call-shape')
        check(type(part.get('index')) is int and part['index'] == 0, 'call-index')
        fn = part.get('function')
        check(isinstance(fn, dict) and set(fn) <= {'name','arguments'}, 'function-shape')
        check(part.get('type', 'function' if n else None) == 'function', 'call-type')
        check(not n or ('id' not in part and 'name' not in fn), 'repeated-identity')
        fragment = fn.get('arguments', '')
        check(isinstance(fragment, str), 'argument-fragment')
        fragments.append(fragment)
    cid, name = parts[0].get('id'), parts[0]['function'].get('name')
    check(isinstance(cid, str) and re.fullmatch('[a-zA-Z0-9_-]{1,128}', cid), 'call-id')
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
        check(type(offset) is int and offset == 1, 'read-offset')
        check(type(limit) is int and 4 <= limit <= 200, 'read-limit')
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
            check(type(count) is int and count == 0, 'transfer-history')
        else:
            check(set(args) == {'brief'}, 'return-fields')
    return cid, name, args


def inspect(db, index, calls, prior):
    active = index < 4
    pos = POSITIONS[min(index, 3)][0]
    (thread, owner, current, root), = db.execute('SELECT Id,AgentId,ActiveRunId,RootId FROM Threads')
    runs = db.execute('SELECT Id,ThreadId,Position,ContinuationOf,Status,ModelCalls,ToolCalls FROM Runs ORDER BY Position').fetchall()
    ids = [row[0] for row in runs]
    require(len(set(ids)) == len(ids) == pos+1 and (thread, ids[:len(prior[1])]) == (prior[0] or thread, prior[1]))
    require(owner == OWNERS[pos] and root == LEAD and current == (ids[-1] if active else None))
    for i, row in enumerate(runs):
        running = active and pos == i
        require(row[1:5] == (thread, i, ids[i-1] if i else None, 1 if running else 2))
        if not running:
            require(row[5:] == [(1,1),(2,2),(1,0)][i])
    for table in ('Tasks','QueuedInputs'):
        require(not db.execute('SELECT 1 FROM '+table).fetchone())
    changes = db.execute('SELECT ThreadId,RunId,CallId,FromId,ToId,IsReturn,Ordinals FROM Handoffs ORDER BY IsReturn').fetchall()
    require(changes == [(thread, ids[i], calls[2*i][0], OWNERS[i], OWNERS[i+1], i, '[]') for i in range(pos)])
    rows = db.execute('''SELECT t.RunId,t.Position,t.CallId,t.Name,t.Arguments,t.Status,t.Result FROM ToolInvocations t
                         LEFT JOIN Runs r ON r.Id=t.RunId ORDER BY r.Position,t.Position''').fetchall()
    require(len(rows) == len(calls) == min(index,3))
    read = None
    for i, (row, call) in enumerate(zip(rows, calls, strict=True)):
        run, number = POSITIONS[i]
        cid, name, args = call
        require(row[:4] == (ids[run], number-1, cid, name) and row[5] == 3 and parse(row[4]) == args)
        result = parse(row[6])
        require(result['Id']==cid and result['Name']==name and result['Error'] is False)
        if i == 1:
            read = result['Text']
            content = FILES['README.md']
            expected = [dict(number=n, text=line) for n,line in enumerate(content.splitlines(True),1)]
            require(parse(read) == dict(error=None, lines=expected, totalLines=4, returned=4, bytes=len(content),
                                        revision=digest(content.encode()), nextOffset=None))
        else:
            require(parse(result['Text']) == {'requested':True})
    return (thread, ids), read


def checkpoint(data, index, calls, prior, counts):
    with closing(sqlite3.connect((data/'agentfletch.db').as_uri()+'?mode=ro', uri=True)) as db:
        db.execute('BEGIN')
        state, read = inspect(db, index, calls, prior)
    files = {p.name:parse(p.read_bytes()) for p in data.glob('*.usage')}
    expected = {state[1][run].lower().replace('-','')+f'-{number}.usage':count
                for (run,number),count in zip(POSITIONS[:index], counts, strict=True)}
    require(files == expected)
    return state, read


def packet(fd, maximum):
    size, = struct.unpack('!I', receive(fd,4))
    require(0 < size <= maximum)
    return receive(fd,size)


def paid(root, meter, index, body, checked, deadline, alive):
    def ready():
        if meter.model == DEEPSEEK:
            meter.check_hour()
        now = time.monotonic()
        require(alive() and time.gmtime().tm_min < 55 and now-checked < 20)
        require(0 <= index < meter.requests)
        require(deadline-now >= (meter.requests-index)*80 and meter.before[3] >= (meter.requests-index)*RESERVE)
        require((index+1)*RESERVE <= meter.limit and meter.spent <= index*RESERVE)
    ready()
    reserve(root,index+1,body)
    ready()
    # The controller's outer alarm remains armed. Bound even slow trickles.
    outer = signal.setitimer(signal.ITIMER_REAL,80)[0]
    start_time = time.monotonic()
    require(outer >= 80)
    with gate(index, 'transport-unsettled'):
        raw = exchange(meter.proxy, COMPLETION, body)
    with gate(index, 'usage-unsettled'):
        count = usage(raw,len(body),os.environ['OLLAMA_API_KEY'],model=meter.model)
    with gate(index, 'settlement-unconfirmed'):
        meter.settle((count['Input'],count['Cached'],count['Output']))
    print('exchange',index+1,'settled',flush=True)
    elapsed = time.monotonic()-start_time
    require(elapsed < 80)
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
    require(not meter or (meter.requests == total and meter.limit == total*RESERVE))
    require(meter is None or meter.model == model)
    prior, calls, counts, first = (None, []), [], [], None
    deadline = checked+total*80+40

    def alive():
        return host.poll() is None and browser.poll() is None

    for index, (run,number) in enumerate(positions):
        with gate(max(0,index-1), 'await-next-request' if index else 'initial-request'):
            body = packet(rx,8192)
        with gate(max(0,index-1), 'checkpoint'):
            prior, read = verify(data,index,calls,prior,counts)
        with gate(index, 'request'):
            if linked:
                linked.admit(body,index,calls,prior,read)
            else:
                first = admit(body,first,calls,read,model)
        require(alive() and deadline-time.monotonic() >= (total-index)*80)
        if meter:
            raw, count = paid(root,meter,index,body,checked,deadline,alive)
            checked = time.monotonic()
        else:
            with gate(index, 'offline-usage'):
                raw = packet(rx,1048576)
                count = usage(raw,len(body),model=model)
        with gate(index, 'settled-response' if meter else 'offline-response'):
            if meter and model == DEEPSEEK:
                meter.check_hour()
            call = linked.proposal(raw,index,prior) if linked else proposal(raw,index)
        if call:
            calls.append(call)
        counts.append(count)
        print('exchange',index+1,'run',run,'local',number,'bytes',len(body),
              'proposal',call[1] if call else 'report',flush=True)
        with gate(index, 'release'):
            require(alive() and time.monotonic() < deadline)
            reply = memoryview(struct.pack('!I',len(raw))+raw)
            while reply:
                reply = reply[os.write(tx,reply):]
    with gate(total-1, 'panel'):
        require(browser.wait(timeout=20)==0)
    with gate(total-1, 'checkpoint'):
        verify(data,total,calls,prior,counts)
        if linked:
            thread, view = parse((data/'ui.json').read_bytes())
            require(thread == prior.parent.lower())
            linked.panel(view, prior)
    if not meter:
        if linked:
            linked.corruptions(data,prior,calls,body)
        else:
            corruptions(data,prior,calls,first,body,read,model)
    return prior,calls,counts


def exercise(data, build, root, meter, model, linked=None):
    edge = 'linked' if linked else 'handoff'
    total = len(linked.POSITIONS if linked else POSITIONS)
    env = {k:os.environ[k] for k in ('PATH','HOME','DOTNET_ROOT') if k in os.environ}
    if model == DEEPSEEK:
        env['TEST_DEEPSEEK'] = '1'
    if linked:
        require(model == DEEPSEEK)
        env['TEST_LINKED'] = '1'
    settings = dict(AGENTFLETCH_PERSONAL='1', AGENTFLETCH_WORKSPACE='handbook', OLLAMA_API_KEY='fixture-ollama-secret')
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
    # The panel requires a configured model even for viewing. Only Offline can run here.
    thread = prior[0].lower()
    log = data/'dispatches'
    before = log.read_bytes() if log.exists() else b''
    require(before == (b'' if meter else b'Ollama\n'*total))
    with gate(total-1, 'reopen'), process(host,env|settings,data) as server:
        start(server,port)
        with process(ui+[thread],env,data) as browser:
            require(browser.wait(timeout=40)==0)
        verify = linked.checkpoint if linked else checkpoint
        verify(data,total,calls,prior,counts)
        require((log.read_bytes() if log.exists() else b'') == before)
        tid,view = parse((data/'ui.json').read_bytes())
        require(tid == thread)
        if linked:
            linked.panel(view, prior)
        answer = view['steps'][-1]['result']
        require(len(answer)<=4096 and (not meter or os.environ['OLLAMA_API_KEY'] not in answer))
        if meter and model == DEEPSEEK:
            meter.check_hour()
        print('Verified restart. Report content withheld.')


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
    except Exception as exc:
        import traceback
        print('Stopped', type(exc).__name__, [f.lineno for f in traceback.extract_tb(exc.__traceback__) if f.filename==__file__])
        sys.exit(1)
