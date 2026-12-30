"""One paired handoff panel turn. Four exchanges with three distinct run identities."""
from contextlib import closing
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
from functional_meter import DEEPSEEK, COMPLETION, Meter, RESERVE, exchange, parse
from reopen import usage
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
    limit = 4 * RESERVE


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


def proposal(raw, index):
    events = [parse(s[5:]) for s in raw.decode().splitlines() if s.startswith('data:') and s[5:].strip() != '[DONE]']
    choices = [c for e in events for c in e['choices']]
    require(all(c['index'] == 0 for c in choices))
    parts = [p for c in choices for p in c['delta'].get('tool_calls', [])]
    finishes = [c['finish_reason'] for c in choices if c.get('finish_reason')]
    if index == 3:
        require(not parts and finishes == ['stop'])
        return None
    require(parts and finishes == ['tool_calls'] and not any(c['delta'].get('content') for c in choices))
    require(all(p['index'] == 0 for p in parts))
    require(all('id' not in p and 'name' not in p['function'] for p in parts[1:]))
    cid, name = parts[0]['id'], parts[0]['function']['name']
    require(re.fullmatch('[a-zA-Z0-9_-]{1,128}', cid) and name == TOOLS[index])
    args = parse(''.join(p['function'].get('arguments', '') for p in parts))
    if index == 1:
        require(set(args) <= {'root','path','offset','limit'} and args['root']=='project' and args['path']=='README.md')
        offset, limit = args.get('offset', 1), args.get('limit', 4)
        require(type(offset) is int and offset == 1 and type(limit) is int and 4 <= limit <= 200)
    else:
        require(isinstance(args, dict))
        validate_brief(args)
        if index == 0:
            require(set(args) <= {'targetId','brief','historyExchanges'} and args['targetId']=='Analyst')
            count = args.get('historyExchanges', 0)
            require(type(count) is int and count == 0)
        else:
            require(set(args) == {'brief'})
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
        require(deadline-now >= (4-index)*80 and meter.before[3] >= (4-index)*RESERVE)
        require((index+1)*RESERVE <= meter.limit and meter.spent <= index*RESERVE)
    ready()
    reserve(root,index+1,body)
    ready()
    # The controller's outer alarm remains armed. Bound even slow trickles.
    outer = signal.setitimer(signal.ITIMER_REAL,80)[0]
    start_time = time.monotonic()
    require(outer >= 80)
    raw = exchange(meter.proxy, COMPLETION, body)
    count = usage(raw,len(body),os.environ['OLLAMA_API_KEY'],model=meter.model)
    meter.settle((count['Input'],count['Cached'],count['Output']))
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


def drive(data, rx, tx, host, browser, root, meter, checked, model):
    require(meter is None or meter.model == model)
    prior, calls, counts, first = (None, []), [], [], None
    deadline = checked+360

    def alive():
        return host.poll() is None and browser.poll() is None

    for index, (run,number) in enumerate(POSITIONS):
        body = packet(rx,8192)
        prior, read = checkpoint(data,index,calls,prior,counts)
        first = admit(body,first,calls,read,model)
        require(alive() and deadline-time.monotonic() >= (4-index)*80)
        if meter:
            raw, count = paid(root,meter,index,body,checked,deadline,alive)
            checked = time.monotonic()
        else:
            raw = packet(rx,1048576)
            count = usage(raw,len(body),model=model)
        if meter and model == DEEPSEEK:
            meter.check_hour()
        call = proposal(raw,index)
        if call:
            calls.append(call)
        counts.append(count)
        print('exchange',index+1,'run',run,'local',number,'bytes',len(body),
              'proposal',call[1] if call else 'report',flush=True)
        require(alive() and time.monotonic() < deadline)
        reply = memoryview(struct.pack('!I',len(raw))+raw)
        while reply:
            reply = reply[os.write(tx,reply):]
    require(browser.wait(timeout=20)==0)
    checkpoint(data,4,calls,prior,counts)
    if not meter:
        corruptions(data,prior,calls,first,body,read,model)
    return prior,calls,counts


def exercise(data, build, root, meter, model):
    env = {k:os.environ[k] for k in ('PATH','HOME','DOTNET_ROOT') if k in os.environ}
    if model == DEEPSEEK:
        env['TEST_DEEPSEEK'] = '1'
    settings = dict(AGENTFLETCH_PERSONAL='1', AGENTFLETCH_WORKSPACE='handbook', OLLAMA_API_KEY='fixture-ollama-secret')
    (data/'agents.json').write_text(json.dumps(dict(version=2,workspace='handbook',
        agents=[dict(name='QA Lead',skills=['test-plan-v1']),dict(name='Analyst',skills=['project-brief-v1'])],
        handoff=dict(parent='QA Lead',child='Analyst',workspace='handbook'))))
    with socket.socket() as sock:
        sock.bind(('127.0.0.1',0))
        port = sock.getsockname()[1]
    host = ['dotnet',build/'ProviderFixture/ProviderFixture.dll',data,str(port)]
    ui = [sys.executable,Path(__file__).resolve().with_name('handoff_ui.py'),'https://localhost:'+str(port)]
    rx,output = os.pipe()
    incoming,tx = os.pipe()
    mode = '--handoff-pipe' if meter else '--handoff-offline'
    try:
        with process(host+[mode,str(output),str(incoming)],env|settings,data,(output,incoming)) as server:
            start(server,port)
            if meter:
                meter.ready()
            checked = time.monotonic()
            with process(ui,env,data) as browser:
                prior,calls,counts = drive(data,rx,tx,server,browser,root,meter,checked,model)
    finally:
        os.close(rx)
        os.close(tx)
    # The panel requires a configured model even for viewing. Only Offline can run here.
    thread = prior[0].lower()
    log = data/'dispatches'
    before = log.read_bytes() if log.exists() else b''
    require(before == (b'' if meter else b'Ollama\n'*4))
    with process(host,env|settings,data) as server:
        start(server,port)
        with process(ui+[thread],env,data) as browser:
            require(browser.wait(timeout=40)==0)
        checkpoint(data,4,calls,prior,counts)
        require((log.read_bytes() if log.exists() else b'') == before)
        tid,view = parse((data/'ui.json').read_bytes())
        require(tid == thread)
        answer = view['steps'][-1]['result']
        require(len(answer)<=4096 and (not meter or os.environ['OLLAMA_API_KEY'] not in answer))
        if meter and model == DEEPSEEK:
            meter.check_hour()
        print('Verified restart. Untrusted synthetic report',ascii(answer))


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
    except BriefError as exc:
        print('Stopped BriefError', *exc.args)
        sys.exit(1)
    except Exception as exc:
        import traceback
        print('Stopped', type(exc).__name__, [f.lineno for f in traceback.extract_tb(exc.__traceback__) if f.filename==__file__])
        sys.exit(1)
