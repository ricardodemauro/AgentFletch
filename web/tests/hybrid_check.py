"""Offline hybrid delivery. Only scripted completions at the CLI entry point."""
from contextlib import closing
import json
import os
from pathlib import Path
import socket
import sqlite3
import struct
import sys
import tempfile
import time

import handoff_check as h
import linked_check as linked
import detached_check as detached
from functional import digest, process, require
from functional_meter import DEEPSEEK, EXTENDED, check, parse
from reopen import usage

STEPS = (4, 3, 3, 2, 1)
POSITIONS = [(r,n) for r,length in enumerate(STEPS) for n in range(1,length+1)]
TOOLS = ('list_skills','load_skill','list_agents','delegate_task','list_skills','load_skill',
         'ask_parent','list_skills','load_skill','answer_child','read_file',None,None)
DIRECT = ('list_skills','load_skill','read_file',None)
SKILL = 'delegation-v1'


def request(edge):
    task = 'delegate_task' if edge == 'linked' else 'detach_task'
    return (f'Review release checks. list_skills then load_skill delegation-v1 before coordination. '
            f'Use list_agents then {task} Analyst. Zero history, no continuation. '
            'Fill 5 brief fields (1200 chars total), omit environment names and findings. '
            'Require ask_parent "Which environment?" first then read_file README.md in full once. '
            'Answer "Use staging". Require in expectedResult and return one JSON object of strings: '
            'source (filename), environment (lowercase), component, required_state (copy values).')


# Reviewed system, model, menu and first-party disclosure fingerprints.
MENUS = {'linked':'09db1cee88bf7ecc26e68aa2b007fc352f6384848e4574273bb3970a1e73da12',
         'detached':'10b5fc5ea4dcf7d2494b2fe297f5fe51fd9aa463481650a39ca3c6b1ec865af2',
         'child':'02e07eff287e45c0b431ff76b3dff418c1f5ed5f06d54f3ccbdc0df900d6b0f7'}
SKILLS = '2763339ee2104d24aab1fd12319911c37f2927b955a92f5553c29a0985eaea1e'
GRANTS = {'linked':['9a01e7dae3d8817d0a87e6054d01e7201fbe3a2b366ce9c54ff3cea3bfed1a89',
                    'b451651d8023a5ac755289acbf7851b1775d9f58b257d35c32d156fbb4da2421'],
          'detached':['eaa9a60bd767b93e625efd3490fd4389c2d9e4cd3a0ec9b2b4aa5a1aa77d69e3',
                      'ef753f3e013496798d2c6e2124abbc56102dc08c03c231c4a93239b06ae122bd']}
# Index in the original six business exchanges, excluding discovery calls.
BUSINESS = (3,6,9,10,11,12)


def pair(call, text='Prior file result omitted. Read again if needed.'):
    cid,name,args = call
    if name not in DIRECT:
        name,args = 'call_tool',dict(name=name,arguments=args)
    return [dict(role='assistant',tool_calls=[dict(id=cid,type='function',function=dict(name=name,arguments=args))]),
            dict(role='tool',tool_call_id=cid,content=text)]


def admit(body,case,index,state,calls,discovery,texts,read):
    check(0 < len(body) <= 16384,'request-size')
    run,_ = POSITIONS[index]
    obj = parse(body)
    messages = obj['messages']
    menu = obj | dict(messages=messages[:1])
    check(digest(json.dumps(menu,sort_keys=True).encode())==MENUS['child' if run%2 else case.EDGE],'menu')
    prompt = request(case.EDGE)
    def prior(n, text=None):
        if text is not None:
            return pair(calls[n],text)
        return [m for call in discovery[n]+[calls[n]] for m in pair(call)]
    tail = [m for call,text in zip(discovery[run],texts[run],strict=True) for m in pair(call,text)]
    if tail:
        for m in messages[-len(tail):]:
            for call in m.get('tool_calls',[]):
                fn=call['function']
                fn['arguments']=parse(fn['arguments'])
        h.history(messages[-len(tail):],tail)
        messages=messages[:-len(tail)]
    if run == 0:
        h.history(messages[1:],[dict(role='user',content='Current checklist data: {"version":0,"items":[]}'),
                                dict(role='user',content=prompt)])
    else:
        linked.check_history(messages,len([x for x in BUSINESS if x<index]),calls,state,prompt,read,prior)


def checkpoint(data,case,index,calls,discovery,prior,counts):
    step=sum(x<index for x in BUSINESS)
    texts=[[] for _ in STEPS]
    expected=[[SKILLS,*GRANTS[case.EDGE]],
              [SKILLS,'8700fe6dce58bfb143b449d47842d5f8deb1269d44add22ee2da6fd0f966c699'],
              [SKILLS,'ddfced397919f5cacac393e80691e0dc36a147bbcf2b5ae35d8cc54e74ce10f9']]
    with closing(sqlite3.connect((data/'agentfletch.db').as_uri()+'?mode=ro',uri=True)) as db:
        db.execute('BEGIN')
        state,read=linked.inspect(db,step,calls,prior,case is detached,discovery=discovery)
        for run,steps in enumerate(discovery):
            for pos,(cid,name,args) in enumerate(steps):
                row,=db.execute('SELECT Name,CallId,Arguments,Status,Result FROM ToolInvocations WHERE RunId=? AND Position=?',
                                (state.runs[run],pos))
                check(row[:2]==(name,cid) and parse(row[2])==args and row[3]==3,'discovery-receipt')
                result=parse(row[4])
                check(result['Name']==name and result['Id']==cid and result['Error'] is False,'discovery-result')
                check(digest(result['Text'].encode())==expected[run][pos],'disclosure')
                texts[run].append(result['Text'])
        if index<len(POSITIONS):
            run,n=POSITIONS[index]
            now=time.monotonic()
            (age,),=db.execute("SELECT (julianday('now')-julianday(StartedUtc))*86400 FROM Runs WHERE Id=?",(state.runs[run],))
            check(0<=age<355,'run-age')
            until=now+355-age
            if n>1:
                until=min(prior.release_by,until)
            check(until-now >= (STEPS[run]-n+1)*80,'run-remaining')
            state=state._replace(release_by=until)
        else:
            for rid in state.runs:
                (duration,),=db.execute('SELECT (julianday(EndedUtc)-julianday(StartedUtc))*86400 FROM Runs WHERE Id=?',(rid,))
                check(0<=duration<360,'duration')
                print('run seconds',round(duration,3),flush=True)
    receipts={state.runs[r].lower().replace('-','')+f'-{n}.usage':count
              for (r,n),count in zip(POSITIONS[:index],counts,strict=True)}
    check(receipts=={p.name:parse(p.read_bytes()) for p in data.glob('*.usage')},'usage')
    check(not state.child or not (data/(state.child.lower()+'.thread')).exists(),'child-exposed')
    return state,read,texts


def validate(raw,name,state):
    proposal=h.response(raw,name if name in DIRECT else 'call_tool')
    if name is None:
        linked.verified_report(proposal)
        return proposal
    cid,wire,args=proposal
    if wire=='call_tool':
        check(set(args)=={'name','arguments'} and args['name']==name,'proxy-target')
        args=args['arguments']
        check(isinstance(args,dict),'proxy-arguments')
    if name in ('list_skills','list_agents','load_skill'):
        check(args==(dict(skill_id=SKILL) if name=='load_skill' else {}),'discovery-arguments')
    else:
        linked.validate(name,args,state)
    return cid,name,args


def script(i, name, data):
    args = {}
    if name == 'load_skill':
        args = dict(skill_id=SKILL)
    if i == 3:
        args = dict(targetId='Analyst',brief=dict(objective='Ask which environment then read README.md',
            relevantContext='Release checks',priorDecisions='None',constraints='Read only',
            expectedResult='Only JSON with string fields source, environment, component and required_state'))
    if i == 6:
        args = dict(text=linked.QUESTION)
    if i == 9:
        with closing(sqlite3.connect(data/'agentfletch.db')) as db:
            task,question = db.execute('SELECT Task,Question FROM Questions').fetchone()
        args = dict(taskId=task.lower(),questionId=question.lower(),text=linked.ANSWER)
    if i == 10:
        args = dict(root='project',path='README.md')
    if name:
        wire,params = (name,args) if name in DIRECT else ('call_tool',dict(name=name,arguments=args))
        delta = dict(tool_calls=[dict(index=0,id='case-'+name,type='function',
                     function=dict(name=wire,arguments=json.dumps(params)))])
    else:
        delta = dict(content=json.dumps(linked.FACTS,indent=2 if i==12 else None))
    frame = dict(id='test',model=DEEPSEEK,choices=[dict(index=0,delta=delta,
                 finish_reason='tool_calls' if name else 'stop')],
                 usage=dict(prompt_tokens=400,completion_tokens=30,total_tokens=430,
                            prompt_tokens_details=dict(cached_tokens=64)))
    return ('data: '+json.dumps(frame)+'\n\ndata: [DONE]\n\n').encode()


def exercise(build, case, transport=None):
    require(__debug__ and linked.POLICY == EXTENDED and case in (linked,detached))
    env = {k:os.environ[k] for k in ('PATH','HOME','DOTNET_ROOT') if k in os.environ}
    env.update(TEST_REVIEW=case.EDGE, TEST_DEEPSEEK='1', TEST_HYBRID='1')
    settings=dict(AGENTFLETCH_PERSONAL='1',AGENTFLETCH_WORKSPACE='handbook',
                  OLLAMA_API_KEY='fixture-ollama-secret',AGENTFLETCH_REVIEW_BUDGET=EXTENDED)
    with tempfile.TemporaryDirectory() as tmp:
        data=Path(tmp)
        folder=data/'workspaces/handbook'
        folder.mkdir(parents=True,mode=0o700)
        source=folder/'README.md'
        source.write_text(linked.FILES[source.name])
        catalog=json.dumps(dict(version=2,workspace='handbook',
            agents=[dict(name='QA Lead',skills=['test-plan-v1']),dict(name='Analyst',skills=['project-brief-v1'])],
            **{case.EDGE:dict(parent='QA Lead',child='Analyst',workspace='handbook')}))
        (data/'agents.json').write_text(catalog)
        with socket.socket() as sock:
            sock.bind(('127.0.0.1',0))
            port=sock.getsockname()[1]
        host=['dotnet',build/'ProviderFixture.dll',data,str(port)]
        ui=[sys.executable,Path(__file__).resolve().with_name('handoff_ui.py'),'https://localhost:'+str(port)]
        rx,output=os.pipe()
        incoming,tx=os.pipe()
        try:
            with process(host+['--hybrid-pipe',str(output),str(incoming)],env|settings,data,(output,incoming)) as server:
                h.start(server,port)
                with process(ui,env,data) as browser:
                    def alive():
                        return server.poll() is None and browser.poll() is None
                    calls,counts,prior=[],[],(None,[])
                    discovery=[[] for _ in STEPS]
                    deadline=time.monotonic()+1080
                    for i,(run,n) in enumerate(POSITIONS):
                        name='detach_task' if i==3 and case is detached else TOOLS[i]
                        with h.gate(i,'preflight'):
                            body=h.packet(rx,16384)
                            prior,read,texts=checkpoint(data,case,i,calls,discovery,prior,counts)
                            admit(body,case,i,prior,calls,discovery,texts,read)
                            check(alive() and deadline-time.monotonic()>=(13-i)*80,'deadline')
                            check(source.read_bytes()==linked.FILES[source.name].encode() and
                                  (data/'agents.json').read_text()==catalog,'fixture')
                        if transport:
                            raw,count=transport(i,body,deadline,
                                lambda: alive() and prior.release_by-time.monotonic()>=(STEPS[run]-n+1)*80)
                        else:
                            raw=script(i,name,data)
                            count=usage(raw,len(body),model=DEEPSEEK)
                        with h.gate(i,'response'):
                            value=validate(raw,name,prior)
                            if name is not None:
                                check(all(c[0]!=value[0] for c in discovery[run]),'duplicate-call-id')
                            if name is None:
                                prior=prior._replace(reports=prior.reports+(value,))
                            elif i in BUSINESS:
                                calls.append(value)
                            else:
                                discovery[run].append(value)
                            counts.append(count)
                            check(alive() and time.monotonic()<min(prior.release_by,deadline),'late')
                            print(case.EDGE,i+1,len(body),name or 'verified report',flush=True)
                            reply=memoryview(struct.pack('!I',len(raw))+raw)
                            while reply:
                                reply=reply[os.write(tx,reply):]
                    require(browser.wait(timeout=30)==0)
                    checkpoint(data,case,13,calls,discovery,prior,counts)
                    thread,view=parse((data/'ui.json').read_bytes())
                    check(thread==prior.parent.lower(),'thread')
                    case.panel(view,prior,prompt=request(case.EDGE))
        finally:
            os.close(rx)
            os.close(tx)
        # Reopen with the same binding and a strictly offline terminal handler.
        with process(host,env|settings,data) as server:
            h.start(server,port)
            with process(ui+[thread],env,data) as browser:
                require(browser.wait(timeout=40)==0)
            require(not (data/'dispatches').exists())
            checkpoint(data,case,13,calls,discovery,prior,counts)
            require(source.read_bytes()==linked.FILES[source.name].encode())
            print('reopened, no redispatch',flush=True)


if __name__ == '__main__':
    require(not {'OLLAMA_API_KEY','OPENROUTER_API_KEY'}.intersection(os.environ))
    exercise(Path(sys.argv[1]).resolve(), dict(linked=linked,detached=detached)[sys.argv[2]])
