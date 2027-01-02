"""Private Linux test controller. Default mock. Never start a second attempt after a reservation."""
from contextlib import closing
from datetime import datetime, timezone
import json
import os
from pathlib import Path
import sqlite3
import subprocess
import sys
import tempfile
import time

from functional import MODEL, digest, require
from functional_meter import COMPLETION, D, Meter, ResponseError, check, estimate, exchange, parse
from handoff_check import response
from reopen import usage

ROOT = Path(__file__).resolve().parents[2]
PROMPT = 'Host instruction\nA synthetic library opens at nine AM. Reply only with the opening hour as a single digit.'
LIMIT = D('.02')
OUTPUT = 256


def durable(path, value):
    with path.open('x') as f:
        f.write(value)
        f.flush()
        os.fsync(f.fileno())
    fd = os.open(path.parent, os.O_DIRECTORY)
    try:
        os.fsync(fd)
    finally:
        os.close(fd)


def verify(folder, grant, state, status):
    with closing(sqlite3.connect((folder/'agentfletch.db').as_uri()+'?mode=ro', uri=True)) as db:
        row, = db.execute("""SELECT lower(s.Owner),lower(s.Id),lower(s.ThreadId),s.Binding,s.Revision,
            lower(c.AdmittedOccurrence),s.Agent,s.State,r.Status,r.ToolCalls,lower(r.Id)
            FROM Schedules s JOIN ScheduleChanges c ON s.Id=c.Schedule
            JOIN Runs r ON r.Id=c.RunId AND r.ThreadId=s.ThreadId""")
        require(row[:-1] == tuple(grant[k] for k in ('Owner','Schedule','ThreadId','Binding','Revision','Occurrence'))
                + ('Pilot',state,status,0))
        require(db.execute('SELECT count(*) FROM Runs').fetchone() == (1,))
        require(db.execute('SELECT count(*) FROM ToolInvocations').fetchone() == (0,))
    with closing(sqlite3.connect((folder/'timers.sqlite').as_uri()+'?mode=ro', uri=True)) as timers:
        require(timers.execute('SELECT count(*) FROM QRTZ_TRIGGERS').fetchone() == (0,))
    return row[-1]


def pilot(folder, live):
    meter = Meter()
    meter.limit = LIMIT
    if live:
        from urllib.request import getproxies
        meter.proxy = digest(getproxies()['https'].encode())
        meter.ready()
    start = time.monotonic()
    env = {k:v for k,v in os.environ.items() if k in
           ('HOME','PATH','DOTNET_ROOT','NUGET_PACKAGES','LANG','TMPDIR')}
    env['AGENTFLETCH_PILOT_DIRECTORY'] = str(folder)
    with subprocess.Popen(['dotnet','test','--project','tests/AgentFletch.IntegrationTests','--no-build',
            '--','--filter-method','AgentFletch.IntegrationTests.ScheduleLedgerTests.SingleQuartzPilot'],
            cwd=ROOT, env=env, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL) as test:
        while not (folder/'request').exists():
            check(test.poll() is None and time.monotonic()-start < 45, 'callback')
            time.sleep(.1)
        grant = parse((folder/'grant').read_bytes())
        require(grant['Binding'] == 'pilot/ollama/gpt-oss:120b/256/v1' and grant['Revision'] == grant['Calls'] == 1
                and grant['Tools'] == 0 and (folder/'request').read_text() == PROMPT)
        run = verify(folder, grant, 'Planning', 1)
        body = json.dumps(dict(model=MODEL, messages=[dict(role='system', content='Executing agent (identity data only): {"id":"Pilot","name":"Pilot"}'),dict(role='user', content=PROMPT)],
            stream=True, stream_options=dict(include_usage=True), max_completion_tokens=OUTPUT),
            separators=(',',':')).encode()
        budget = estimate(131072,0,OUTPUT)
        require(len(body) <= 512 and 0 < budget < LIMIT)
        print('request bytes',len(body),'sha256',digest(body),'estimate',budget,flush=True)
        expiry = datetime.fromisoformat(grant['Expires'])
        durable(folder/'reserved',json.dumps(dict(run=run,grant=grant,sha256=digest(body),usd=str(LIMIT))))
        check(test.poll() is None and time.monotonic()-start < 45 and (folder/'grant').exists() and
              120 < (expiry-datetime.now(timezone.utc)).total_seconds() <= 600, 'authority')
        if live:
            print('single inference attempted',flush=True)
            raw = exchange(meter.proxy, COMPLETION, body)
            tokens = usage(raw,len(body),os.environ['OLLAMA_API_KEY'])
            check(0 < tokens['Output'] <= OUTPUT, 'output-limit')
            meter.settle((tokens['Input'], tokens['Cached'], tokens['Output']))
            durable(folder/"usage", json.dumps(dict(run=run, tokens=tokens, debit=str(meter.spent))))
            answer = response(raw,None).strip()
            check(answer == '9','answer')
        else:
            answer = '9'
        tmp = folder/'verified'
        durable(tmp,answer)
        tmp.rename(folder/'settled')
        check(test.wait(timeout=25)==0, 'runner')
        require((folder/'grant.revoked').exists() and not (folder/'grant').exists())
        require(run == verify(folder,grant,'Paused',2))
        print('PASS', 'live' if live else 'mock', 'answer 9, revoked, same run after reopen, no triggers')


if __name__ == '__main__':
    os.umask(0o077)
    try:
        if sys.argv[1:] == ['--single-approved-gpt-oss']:
            # Fixed single-use private journal. Keep even on ambiguous transmission.
            folder = Path.home()/'.agentfletch-v3-one-shot'
            folder.mkdir(mode=0o700)
            pilot(folder,True)
        else:
            require(len(sys.argv)==1)
            with tempfile.TemporaryDirectory() as tmp:
                pilot(Path(tmp),False)
    except Exception as error:
        print('STOP',str(error) if isinstance(error, ResponseError) else type(error).__name__)
        sys.exit(1)
