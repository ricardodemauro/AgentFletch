"""One-shot browser acceptance on private, previously inspected synthetic fixtures."""
import hashlib
import json
import os
from pathlib import Path
import select
import shutil
import socket
import sqlite3
import struct
import subprocess
import sys
import tempfile
import time
from contextlib import closing, contextmanager

MODEL = 'gpt-oss:120b'


def require(condition):
    if not condition:
        raise ValueError("verification failed")


def digest(data):
    return hashlib.sha256(data).hexdigest()


def inspect(folder, case, turns):
    todo = case == 'checklist'
    with closing(sqlite3.connect((folder/'agentfletch.db').as_uri()+'?mode=ro', uri=True)) as db:
        (thread, agent, active), = db.execute('select Id,AgentId,ActiveRunId from Threads')
        require(active is None or turns == 0)
        require(agent == ('Cloud checklist' if todo else 'Directory') + '/v1/ollama/' + MODEL)
        require(db.execute('select count(*) from QueuedInputs').fetchone() == (0,))
        runs = db.execute('select ModelCalls,ToolCalls,Status from Runs where ThreadId=? order by Position', (thread,)).fetchall()
        if turns:
            require(runs == [(2,1,2)] + ([(2,1,2) if todo else (1,0,2)] if turns == 2 else []))
        calls = db.execute('select Name,ToolInvocations.Status,CallId,Arguments,Result from ToolInvocations join Runs on Runs.Id=RunId where Runs.ThreadId=? order by Runs.Position', (thread,)).fetchall()
        require(len(calls) == (2 if todo and turns != 1 else 1))
        for n,(name,status,cid,args,result) in enumerate(calls):
            result = json.loads(result)
            require(status == 3 and result['Id'] == cid and result['Name'] == name and not result['Error'])
            if todo:
                items = [dict(id='item1',title='Pack kit',status=['pending','completed'][n])]
                require(name == 'write_todo' and json.loads(args) == dict(expectedVersion=n,items=items))
                require(json.loads(result['Text']) == dict(schema='todo.v1',outcome='applied',current=dict(version=n+1,items=items)))
            else:
                require(name == 'directory_lookup' and json.loads(args) == {'id':7} and json.loads(result['Text']) == 'HARBOR-47')
        return thread.lower(), cid, json.loads(args), result['Text']


@contextmanager
def process(command, env, folder, pipes=()):
    child = subprocess.Popen(command, env=env, cwd=folder, pass_fds=pipes, stdin=subprocess.DEVNULL,
                             stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    for fd in pipes:
        os.close(fd)
    try:
        yield child
    finally:
        if child.poll() is None:
            child.kill()
        child.wait()


def exercise(fixture, source, case, send):
    with tempfile.TemporaryDirectory() as tmp:
        folder = Path(tmp)
        require(not any(source.glob('agentfletch.db-*')))
        for f in [source/'agentfletch.db', *source.glob('*.thread'), *source.glob('*.usage')]:
            require(f.is_file() and not f.is_symlink())
            shutil.copy(f, folder)
        thread, *_ = inspect(folder, case, 1)
        require(len(list(folder.glob('*.thread'))) == 1 and len(list(folder.glob('*.usage'))) == 2)
        old = set(folder.glob('*.usage'))
        env = {k:os.environ[k] for k in ('PATH','HOME','DOTNET_ROOT') if k in os.environ}
        with socket.socket() as sock:
            sock.bind(('127.0.0.1',0))
            port = str(sock.getsockname()[1])
        read, output = os.pipe()
        incoming, write = os.pipe()
        host = ['dotnet',fixture/'ProviderFixture.dll',folder,port,'--private-pipe',str(output),str(incoming)]
        ui = [sys.executable,Path(__file__).with_name('reopen_ui.py'),case,'https://localhost:'+port+'/t/'+thread]
        settings = {'OLLAMA_API_KEY':'fixture-ollama-secret','AGENTFLETCH_'+case.upper():'1'}
        with os.fdopen(read,'rb',0) as rx, os.fdopen(write,'wb') as tx, process(host,env|settings,folder,(output,incoming)) as server:
            end = time.monotonic()+25
            while True:
                require(server.poll() is None and time.monotonic()<end)
                try:
                    with socket.create_connection(('127.0.0.1',int(port)),timeout=1):
                        break
                except OSError:
                    time.sleep(.1)
            with process(ui,env,folder) as browser:
                for number in range(1,3 if case=='checklist' else 2):
                    def receive(count):
                        data = b''
                        while len(data)<count:
                            require(select.select([rx],[],[],25)[0] and browser.poll() is None)
                            chunk = rx.read(count-len(data))
                            require(chunk)
                            data += chunk
                        return data
                    size, = struct.unpack('!I',receive(4))
                    require(0<size<=8192)
                    body = receive(size)
                    reply, expected = send(case,number,thread,folder,body)
                    tx.write(struct.pack('!I',len(reply))+reply)
                    tx.flush()
                    until = time.monotonic()+10
                    while not (added := set(folder.glob('*.usage'))-old):
                        require(time.monotonic()<until and browser.poll() is None)
                        time.sleep(.05)
                    receipt, = added
                    require(json.loads(receipt.read_bytes()) == expected and receipt.name.endswith(f'-{number}.usage'))
                    old.add(receipt)
                require(browser.wait(timeout=30)==0 and set(folder.glob('*.usage'))==old)
                require(inspect(folder,case,2)[0]==thread)
                print(case,'browser, receipts and reload passed',flush=True)
