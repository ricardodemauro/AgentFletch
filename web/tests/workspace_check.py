"""One fresh, fixed two-document Workspace turn. No other conversation or route."""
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
import tempfile
import time
from contextlib import closing

from functional import MODEL, digest, process, require
from functional_meter import COMPLETION, Meter, RESERVE, exchange, parse
from reopen import usage

FIRST = '8f7e98feb38a8e7593247e656ce1f14b07180c3649c6b691c8ee7baed3a5997c'
ANALYST_FIRST = 'fb27fb80c12a6226655767a2f20bd1f4f15939494d005fb0f2a424cf73b6deca'
ANALYST = 'Workspace · Analyst · Project brief v1 · handbook/v1/ollama/' + MODEL
FILES = {
    'README.md': '# Reconnect\nAfter a lost acknowledgement, inspect the history and pending messages before dismissing the warning. Never resend automatically.\n',
    'restart-notes.md': '# Restart\nRestart with the same directory. Reconnect, pair again and verify the same transcript. Restart invalidates sessions.\n',
}
AGENT = 'Workspace · handbook/v1/ollama/' + MODEL


class WorkspaceMeter(Meter):
    limit = 5 * RESERVE


def comparable(payload):
    # Native serializers can escape punctuation differently inside JSON strings.
    # Compare only those embedded documents structurally. Keep all other fields.
    from copy import deepcopy
    obj = deepcopy(payload)
    for message in obj['messages']:
        for call in message.get('tool_calls', []):
            fn = call['function']
            fn['arguments'] = parse(fn['arguments'])
    if obj['messages']:
        prefix = 'Current checklist data: '
        content = obj['messages'][1]['content']
        require(content.startswith(prefix))
        obj['messages'][1]['content'] = parse(content[len(prefix):])
    return json.dumps(obj, sort_keys=True)


def admit(body, number, expected, remaining, analyst=False):
    require(1 <= number <= 5 and 0 < len(body) <= 8192 and remaining >= (6-number)*80)
    obj = parse(body)
    require(obj['model'] == MODEL and obj['stream'] is True and obj['max_completion_tokens'] == 1536)
    require(digest(body) == (ANALYST_FIRST if analyst else FIRST) if number == 1 else expected is not None and comparable(obj) == comparable(expected))
    return obj


class ChecklistCount(ValueError):
    """The user requested exactly three tester steps."""


class ChecklistStatus(ValueError):
    """This fixture additionally expects an entirely unstarted plan."""


def proposal(raw, number, reads, written, analyst=False):
    chunks = [parse(s[5:]) for s in raw.decode().splitlines() if s.startswith('data:') and s[5:].strip() != '[DONE]']
    calls = [call for chunk in chunks for choice in chunk['choices'] for call in choice['delta'].get('tool_calls', [])]
    finishes = [c['finish_reason'] for chunk in chunks for c in chunk['choices'] if c.get('finish_reason')]
    if not calls:
        require((reads == FILES.keys() if analyst else written) and finishes == ['stop'])
        return None
    require(not written and number < 5 and finishes == ['tool_calls'])
    require(all(c['index'] == 0 for c in calls) and all('id' not in c and 'name' not in c['function'] for c in calls[1:]))
    cid, name = calls[0]['id'], calls[0]['function']['name']
    require(re.fullmatch('[a-zA-Z0-9_-]{1,128}', cid))
    args = parse(''.join(c['function'].get('arguments', '') for c in calls))
    if name == 'write_todo':
        require(not analyst and reads == FILES.keys() and set(args) == {'expectedVersion','items'} and args['expectedVersion'] == 0)
        items = args['items']
        require(isinstance(items,list))
        if len(items) != 3:
            raise ChecklistCount()
        if not all(isinstance(item,dict) and item.get('status') == 'pending' for item in items):
            raise ChecklistStatus()
    else:
        require(args['root'] == 'project')
        if name == 'read_file':
            require(set(args) <= {'root','path','offset','limit'} and args['path'] in FILES)
        else:
            require(name in ('glob','grep') and set(args) <= ({'root','pattern','text'} if name == 'grep' else {'root','pattern'}))
            if name == 'grep':
                require(isinstance(args['text'],str) and 0 < len(args['text'].encode()) <= 1024)
            pattern = args.get('pattern') if args.get('pattern') is not None else '**'
            require(all(re.fullmatch(r'[a-zA-Z0-9_*?.-]+',part) and not part.startswith('.') for part in pattern.split('/')))
    return cid, name, args


def receipt(data, calls, active, analyst=False, *, agent_id=AGENT):
    with closing(sqlite3.connect((data/'agentfletch.db').as_uri()+'?mode=ro', uri=True)) as db:
        (thread, agent, current), = db.execute('SELECT Id,AgentId,ActiveRunId FROM Threads')
        (run, owner, status), = db.execute('SELECT Id,ThreadId,Status FROM Runs')
        require(owner == thread and agent == (ANALYST if analyst else agent_id) and current == (run if active else None) and status == (1 if active else 2))
        require(not db.execute('SELECT 1 FROM QueuedInputs').fetchone())
        rows = db.execute('SELECT RunId,CallId,Name,Arguments,Status,Result FROM ToolInvocations ORDER BY Position').fetchall()
        require(len(rows) == len(calls))
        for row, (cid,name,args) in zip(rows,calls,strict=True):
            rid, saved_id, tool, arguments, status, result = row
            require((rid,saved_id,tool,parse(arguments),status) == (run,cid,name,args,3))
            result = parse(result)
            require(result['Id'] == cid and result['Name'] == name and not result['Error'])
        return thread.lower(), run.lower().replace('-',''), result['Text'] if calls else None


def extend(obj, call, text, reads, *, files=FILES):
    cid, name, args = call
    result = parse(text)
    if name == 'write_todo':
        current = dict(version=1, items=args['items'])
        require(result == dict(schema='todo.v1',outcome='applied',current=current))
        obj['messages'][1]['content'] = 'Current checklist data: ' + json.dumps(current,separators=(',',':'))
        obj['tools'] = [t for t in obj['tools'] if t['function']['name'] != 'write_todo']
    else:
        require(result['error'] is None)
        if name == 'read_file':
            path = args['path']
            require(''.join(line['text'] for line in result['lines']) == files[path])
            reads.add(path)
        else:
            require(all(hit['path'] in files for hit in result['items']))
    obj['messages'].extend([
        dict(role='assistant',tool_calls=[dict(id=cid,type='function',function=dict(name=name,arguments=json.dumps(args,separators=(',',':'))))]),
        dict(role='tool',tool_call_id=cid,content=text)])
    return obj


def offline(number, analyst=False):
    steps = [('glob',dict(root='project',pattern='*.md')),
             *[('read_file',dict(root='project',path=p)) for p in FILES],
             ('write_todo',dict(expectedVersion=0,items=[
                 dict(id=str(i),title=t,status='pending') for i,t in enumerate([
                     'Check history & don’t resend (README.md)', 'Check pending input (README.md)', 'Pair again (restart-notes.md)'])]))]
    if analyst:
        steps.pop()  # Finish after both reads without proposing a write.
    delta = dict(content='Offline fixture. No live reconnect tested.')
    if number <= len(steps):
        name,args = steps[number-1]
        delta = dict(tool_calls=[dict(index=0,id='sample'+str(number),type='function',
                     function=dict(name=name,arguments=json.dumps(args)))])
    frame = dict(id='test',model=MODEL,choices=[dict(index=0,delta=delta,
                 finish_reason='tool_calls' if number<=len(steps) else 'stop')],
                 usage=dict(prompt_tokens=400,completion_tokens=30,total_tokens=430,
                            prompt_tokens_details=dict(cached_tokens=64)))
    return ('data: '+json.dumps(frame)+'\n\ndata: [DONE]\n\n').encode()


def receive(fd, count):
    data = b''
    while len(data) < count:
        require(select.select([fd],[],[],30)[0])
        part = os.read(fd,count-len(data))
        require(part)
        data += part
    return data


def reserve(root, number, body):
    with (root/f'reserved-{number}').open('x') as f:
        json.dump([number,digest(body),str(RESERVE)],f)
        f.flush()
        os.fsync(f.fileno())
    fd = os.open(root,os.O_DIRECTORY)
    try:
        os.fsync(fd)
    finally:
        os.close(fd)


def drive(data, rx, tx, server, browser, root, meter, checked, analyst=False):
    calls, reads, expected, written = [], set(), None, False
    deadline = checked + 440
    for number in range(1,6):
        size, = struct.unpack('!I',receive(rx,4))
        require(0 < size <= 8192)
        body = receive(rx,size)
        obj = admit(body,number,expected,deadline-time.monotonic(),analyst)
        thread,run,_ = receipt(data,calls,True,analyst)
        require(server.poll() is None and browser.poll() is None)
        print('request',number,'bytes',size,flush=True)
        if meter:
            require(time.gmtime().tm_min < 55 and time.monotonic()-checked < 20)
            require(number*RESERVE <= meter.limit and meter.before[3] >= (6-number)*RESERVE)
            reserve(root,number,body)
            require(deadline-time.monotonic() >= (6-number)*80 and time.monotonic()-checked < 20)
            require(server.poll() is None and browser.poll() is None and time.gmtime().tm_min < 55)
            raw = exchange(meter.proxy,COMPLETION,body)
        else:
            raw = offline(number,analyst)
        counts = usage(raw,size,os.environ['OLLAMA_API_KEY'] if meter else None)
        if meter:
            meter.settle((counts['Input'],counts['Cached'],counts['Output']))
            checked = time.monotonic()
        call = proposal(raw,number,reads,written,analyst)
        require(server.poll() is None and browser.poll() is None and time.monotonic() < deadline)
        packet = memoryview(struct.pack('!I',len(raw))+raw)
        while packet:
            packet = packet[os.write(tx,packet):]
        if call:
            calls.append(call)
            written = call[1]=='write_todo'
            # Wait for the next request header before reading the committed result.
            require(select.select([rx],[],[],12)[0])
            tid,rid,text = receipt(data,calls,True,analyst)
            require((tid,rid)==(thread,run))
            expected = extend(obj,call,text,reads)
            print('verified',call[1],digest(call[0].encode())[:12],flush=True)
        else:
            require(browser.wait(timeout=20)==0)
        require(parse((data/f'{run}-{number}.usage').read_bytes())==counts)
        if not call:
            require(receipt(data,calls,False,analyst)[:2]==(thread,run))
            return thread, calls
    raise ValueError()


def start(server,port):
    end = time.monotonic()+25
    while True:
        require(server.poll() is None and time.monotonic()<end)
        try:
            with socket.create_connection(('127.0.0.1',port),timeout=1):
                return
        except OSError:
            time.sleep(.1)


def exercise(data, build, root, meter, analyst=False):
    env = {k:os.environ[k] for k in ('PATH','HOME','DOTNET_ROOT') if k in os.environ}
    settings = dict(AGENTFLETCH_PERSONAL='1',AGENTFLETCH_WORKSPACE='handbook')
    if analyst:
        env['TEST_ANALYST'] = '1'
        (data/'agents.json').write_text(json.dumps(dict(version=2,workspace='handbook',
            agents=[dict(name='Analyst',skills=['project-brief-v1'])])))
    with socket.socket() as sock:
        sock.bind(('127.0.0.1',0))
        port = sock.getsockname()[1]
    rx,output = os.pipe()
    incoming,tx = os.pipe()
    host = ['dotnet',build/'ProviderFixture/ProviderFixture.dll',data,str(port),'--workspace-pipe',str(output),str(incoming)]
    ui = [sys.executable,Path(__file__).resolve().with_name('workspace_ui.py'),'https://localhost:'+str(port)]
    try:
        with process(host,env|settings|dict(OLLAMA_API_KEY='fixture-ollama-secret'),data,(output,incoming)) as server:
            start(server,port)
            if meter:
                meter.ready()
                print('stable account preflight',flush=True)
            checked = time.monotonic()
            with process(ui,env,data) as browser:
                thread,calls = drive(data,rx,tx,server,browser,root,meter,checked,analyst)
    finally:
        os.close(rx)
        os.close(tx)
    with process(['dotnet',build/'Host/AgentFletch.Web.dll',data,str(port)],env|settings,data) as server:
        start(server,port)
        with process(ui+[thread],env,data) as browser:
            require(browser.wait(timeout=40)==0)
        require(receipt(data,calls,False,analyst)[0]==thread)
        tid,state,answer = parse((data/'ui.json').read_bytes())
        expected = dict(version=0,items=[]) if analyst else dict(version=1,items=calls[-1][2]['items'])
        require(tid==thread and state['checklist']==expected)
        require(state['workspaceReceipts']==[call[1] for call in calls])
        require(state['directoryUsage']['complete'] and state['directoryUsage']['reported']==len(calls)+1)
        print('verified browser, receipts and read-only restart',flush=True)
        if meter:
            # Only public synthetic UI output for manual factual review.
            evidence = json.dumps([[i['title'] for i in state['checklist']['items']],answer],ensure_ascii=False)
            require(os.environ['OLLAMA_API_KEY'] not in evidence and len(evidence)<=8192)
            print('Untrusted UI output',ascii(evidence))


def fingerprint(build):
    for name in ['AgentFletch.Web.dll','AgentFletch.Tools.FileSystem.dll',
                 *(p.relative_to(build/'Host') for p in (build/'Host/wwwroot').iterdir())]:
        require((build/'Host'/name).read_bytes()==(build/'ProviderFixture'/name).read_bytes())
    return {str(p.relative_to(build)):digest(p.read_bytes()) for p in build.rglob('*') if p.is_file()}


def main(mode, directory, manifest=None):
    analyst = mode in ('--analyst-offline','--analyst-live-once')
    if analyst:
        mode = mode.replace('--analyst-', '--')
    run_case(mode, directory, manifest, ANALYST_FIRST if analyst else FIRST, FILES, WorkspaceMeter,
             lambda data, build, root, meter: exercise(data, build, root, meter, analyst))


def run_case(mode, directory, manifest, first, files, meter_type, scenario):
    require(__debug__ and mode in ('--offline','--live-once'))
    build = Path(directory).resolve()
    hashes = fingerprint(build)
    root = meter = None
    if mode=='--live-once':
        plan = parse(Path(manifest).read_bytes())
        root = Path(manifest).resolve().parent
        require(root.stat().st_mode & 0o077 == 0 and plan['build']==hashes and plan['request']==first)
        require(plan['files']=={k:digest(v.encode()) for k,v in files.items()})
        meter = meter_type(plan['proxy'])
        meter.verify_plan(plan)
        with (root/'consumed').open('x') as f:
            f.write(digest(Path(manifest).read_bytes()))
            f.flush()
            os.fsync(f.fileno())
        fd = os.open(root,os.O_DIRECTORY)
        try:
            os.fsync(fd)
        finally:
            os.close(fd)
        def expired(*_):
            raise TimeoutError()
        signal.signal(signal.SIGALRM, expired)
        signal.alarm(570)
    try:
        disposable(build,root,meter,files,scenario)
    finally:
        if meter:
            signal.alarm(0)


def disposable(build,root,meter,files,scenario):
    with tempfile.TemporaryDirectory() as tmp:
        data = Path(tmp)
        folder = data/'workspaces/handbook'
        folder.mkdir(mode=0o700,parents=True)
        for name,text in files.items():
            (folder/name).write_text(text)
            (folder/name).chmod(0o400)
        folder.chmod(0o500)
        try:
            scenario(data,build,root,meter)
        finally:
            if (data/'browser-stop').exists():
                print('Browser stopped at', (data/'browser-stop').read_text())
            folder.chmod(0o700)
            require({p.name:p.read_text() for p in folder.iterdir()}==files)
    require(not data.exists())


if __name__=='__main__':
    try:
        main(*sys.argv[1:])
    except Exception as exc:
        import traceback
        print('Stopped',type(exc).__name__,[f.lineno for f in traceback.extract_tb(exc.__traceback__) if f.filename==__file__])
        sys.exit(1)
