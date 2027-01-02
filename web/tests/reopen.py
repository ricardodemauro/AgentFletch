"""Offline by default. Live use needs a reviewed private manifest for both synthetic fixtures."""
import json
import os
from pathlib import Path
import re
import signal
import sys
import time

from functional import MODEL, digest, exercise, inspect, require
from functional_meter import DEEPSEEK, COMPLETION, Meter, ResponseError, check, exchange, parse

ITEM = dict(id='item1', title='Pack kit', status='completed')
UPDATE = dict(expectedVersion=1, items=[ITEM])


def continuation(first, current, receipt):
    cid,args,text = receipt
    require(args == UPDATE and re.fullmatch('[a-zA-Z0-9_-]{1,128}',cid))
    prior = parse(first)
    messages = prior['messages']
    messages[1] = dict(role='user',content='Current checklist data: '+json.dumps(
        dict(version=2,items=[ITEM]), separators=(',',':')))
    function = dict(name='write_todo',arguments=json.dumps(args,separators=(',',':')))
    messages.extend([dict(role='assistant',tool_calls=[dict(id=cid,type='function',function=function)]),
                     dict(role='tool',tool_call_id=cid,content=text)])
    require(current == prior)


def mock(todo, *, model=MODEL):
    delta = dict(content='Pack kit completed.' if todo == 'reply' else 'HARBOR-47')
    if todo == 'proposal':
        delta = dict(tool_calls=[dict(index=0,id='sample',type='function',
                                     function=dict(name='write_todo',arguments=json.dumps(UPDATE)))])
    frame = dict(id='test',model=model,choices=[dict(index=0,delta=delta,
                 finish_reason='tool_calls' if todo == 'proposal' else 'stop')],
                 usage=dict(prompt_tokens=400,completion_tokens=30,total_tokens=430,
                            prompt_tokens_details=dict(cached_tokens=64)))
    return ('data: '+json.dumps(frame)+'\n\ndata: [DONE]\n\n').encode()


def frames(raw):
    try:
        lines = raw.decode().splitlines()
    except UnicodeError:
        raise ResponseError('sse-encoding') from None
    data = [s[5:].strip() for s in lines if s.startswith('data:')]
    check(len(data) >= 2 and data[-1] == '[DONE]' and data.count('[DONE]') == 1, 'sse-terminal')
    try:
        chunks = [parse(s) for s in data[:-1]]
    except (ValueError, RecursionError):
        raise ResponseError('sse-json') from None
    check(all(isinstance(c, dict) for c in chunks), 'sse-object')
    return chunks


def usage(raw, size, key=None, *, model=MODEL):
    require(model in (MODEL, DEEPSEEK))
    chunks = frames(raw)
    check(all('error' not in c for c in chunks), 'provider-error')
    check(all(c.get('model') == model for c in chunks), 'model')
    if key:
        try:
            deltas = [choice['delta'] for c in chunks for choice in c['choices']]
            for field in ('content','reasoning','reasoning_content'):
                check(key not in ''.join(d.get(field) or '' for d in deltas), 'reflection')
            check(key not in ''.join(call['function'].get('arguments','') for d in deltas
                                     for call in d.get('tool_calls',[])), 'reflection')
        except (KeyError, AttributeError, TypeError):
            raise ResponseError('reflection-scan-shape') from None
        check(key not in json.dumps(chunks,ensure_ascii=False,default=str), 'reflection')
    records = [c['usage'] for c in chunks if c.get('usage') is not None]
    check(len(records) == 1, 'usage-count')
    try:
        counts = records[0]
        i,c,o = counts['prompt_tokens'],counts['prompt_tokens_details']['cached_tokens'],counts['completion_tokens']
        total = counts['total_tokens']
    except (KeyError, TypeError):
        raise ResponseError('usage-fields') from None
    check(all(type(n) is int and n >= 0 for n in (i,c,o,total)), 'usage-type')
    check(i+o == total and c <= i, 'usage-total')
    return dict(Input=i,Cached=c,Output=o,Bytes=size)


class Controller:
    def __init__(self, plan, root, live):
        self.plan = plan
        self.root = root
        self.live = live
        self.index = 0
        self.meter = Meter(plan.get("proxy"))

    def send(self,case,number,thread,folder,body):
        require((case,number) == [('directory',1),('checklist',1),('checklist',2)][self.index])
        obj = parse(body)
        require(obj['model']==MODEL and obj['max_completion_tokens']==1536 and obj['stream'] is True)
        require(set(obj)=={'model','stream','stream_options','messages','tools','max_completion_tokens'})
        fn, = obj['tools']
        require(fn['function']['name']==('directory_lookup' if case=='directory' else 'write_todo'))
        if number==1:
            self.first = body
            self.started = time.monotonic()
            if self.live:
                require(digest(body)==self.plan[case]['request'])
            else:
                print(case,'offline request sha256',digest(body))
        else:
            saved,*receipt = inspect(folder,case,0)
            require(saved==thread)
            continuation(self.first,obj,receipt)
        self.index += 1
        print(case,number,'request bytes',len(body),flush=True)
        if self.live:
            require(thread==self.plan[case]['thread'] and time.gmtime().tm_min < 55)
            require(time.monotonic()-self.checked < 20 and time.monotonic()-self.started < 49)
            # No persistent send queue. A crash leaves the entire plan consumed.
            with (self.root/f'reserved-{self.index}').open('x') as f:
                json.dump([self.plan['build'],case,thread,number,digest(body),'0.025'],f)
                f.flush()
                os.fsync(f.fileno())
            raw = exchange(self.plan['proxy'],COMPLETION,body)
        else:
            raw = mock(['recall','proposal','reply'][self.index-1])
        expected = usage(raw,len(body),os.environ['OLLAMA_API_KEY'] if self.live else None)
        if self.live:
            self.meter.settle((expected['Input'],expected['Cached'],expected['Output']))
            self.checked = time.monotonic()
        return raw,expected


def main(mode, directory, manifest):
    require(__debug__ and mode in ('--offline','--live-once'))
    fixture = Path(directory).resolve()
    root = Path(manifest).resolve().parent
    plan = parse(Path(manifest).read_bytes())
    live = mode=='--live-once'
    control = Controller(plan,root,live)
    if live:
        require(plan['build']=={str(p.relative_to(fixture)):digest(p.read_bytes())
                                for p in fixture.rglob('*') if p.is_file()})
        require(root.stat().st_mode & 0o077 == 0)
        with (root/'consumed').open('x') as marker:
            marker.write(digest(Path(manifest).read_bytes()))
            marker.flush()
            os.fsync(marker.fileno())
        fd = os.open(root,os.O_DIRECTORY)
        try:
            os.fsync(fd)
        finally:
            os.close(fd)
        signal.alarm(300)
    for case in ('directory','checklist'):
        source = Path(plan[case]['source'])
        if live:
            require(digest((source/'agentfletch.db').read_bytes())==plan[case]['database'])
            control.meter.ready()
            control.checked = time.monotonic()
        exercise(fixture,source,case,control.send)
    require(control.index==3)


if __name__ == '__main__':
    try:
        main(*sys.argv[1:])
    except Exception as exc:
        import traceback
        print('Stopped',type(exc).__name__,[f.lineno for f in traceback.extract_tb(exc.__traceback__) if f.filename==__file__])
        sys.exit(1)
