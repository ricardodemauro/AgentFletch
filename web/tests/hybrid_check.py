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
from functional import MODEL, digest, process, require
from functional_meter import DEEPSEEK, EXTENDED, ResponseError, check, parse, completion_limit
from reopen import usage
from rubric import Outcome, review

STEPS = (4, 3, 3, 2, 1)
MAX_REQUESTS = sum(STEPS)
DIRECT = ('list_skills','load_skill','read_file',None)
# Classification only. Never offer additional actions through next_action.
NATIVE = ('list_skills','load_skill','glob','grep','read_file','edit_file','write_file','write_todo')
SKILL = 'delegation-v1'
REPORT_LIMIT = 400
REPORT_RULE = f'Report only filename, environment, component and required state in at most {REPORT_LIMIT} characters.'
FIRST_ANSWER = ('list_skills','load_skill','call_tool')
REJECTION = dict(code='skill_not_loaded',executed=False,field=None,expected=None,
                 hint='Load the permitted skill in this run first.')


def request(edge):
    task = 'delegate_task' if edge == 'linked' else 'detach_task'
    return ('Release checks. load_skill delegation-v1 first (list_skills optional). '
            f'Use list_agents then {task} Analyst. Zero history, no continuation. '
            'Fill 5 brief fields (1200 chars total), omit environment names and findings. '
            'Require ask_parent "Which environment?" first then read_file README.md in full once. '
            f'Answer "Use staging". Follow and copy exactly into expectedResult: "{REPORT_RULE}"')


# Complete synthetic answers independently checked against the two-row README.
# Never score a prefix, extract a match from unrelated prose or rewrite delivery.
REPORTS = {
    'In staging, dashboard must be open (README.md).': Outcome.PASS,
    'In staging, the dashboard must be open (README.md).': Outcome.PASS,
    'README.md: In staging, the dashboard must be open.': Outcome.PASS,
    'The dashboard must be open in staging (README.md).': Outcome.PASS,
    'In staging, the dashboard must be closed (README.md).': Outcome.FACT,
}


def verified_report(text):
    check(0 < len(text) <= 512, 'report-size')
    check(len(text) <= REPORT_LIMIT, 'report-length')
    if text.lstrip().startswith('{'):
        return linked.verified_report(text)
    fields = sorted(f'{key}: {value}' for key, value in linked.FACTS.items())
    if sorted(text.split('\n')) == fields:
        return linked.FACTS
    verdict = review(text, REPORTS)
    check(verdict is Outcome.PASS, 'report-' + verdict.value)
    return linked.FACTS


# Reviewed system, model, menu and first-party disclosure fingerprints.
MENUS = {'linked':'da11ca682611d1a41c00c37232a8d37f7813f08c2c7f2bae79e5327feef42034',
         'detached':'0410f27d85588b09c28e0a3bb98b431405426ac3b8b6a93edfcfee3122049e37',
         'child':'02e07eff287e45c0b431ff76b3dff418c1f5ed5f06d54f3ccbdc0df900d6b0f7'}
# Both captured GPT envelopes match the corresponding linked/child menus
# above apart from the pinned model and completion budget.
GPT_MENUS = {'linked':'7b591aca77b79851e090c3801763ed088b7a1f0bdf5757a94d7a6d50e424a8c8',
             'child':'c79362845de6eb6f92f24c869b7a95ea6b46016b318f99d1a66b7a457577d3fe'}
SKILLS = '2763339ee2104d24aab1fd12319911c37f2927b955a92f5553c29a0985eaea1e'
GRANTS = {'linked':['9a01e7dae3d8817d0a87e6054d01e7201fbe3a2b366ce9c54ff3cea3bfed1a89',
                    'b451651d8023a5ac755289acbf7851b1775d9f58b257d35c32d156fbb4da2421'],
          'detached':['eaa9a60bd767b93e625efd3490fd4389c2d9e4cd3a0ec9b2b4aa5a1aa77d69e3',
                      'ef753f3e013496798d2c6e2124abbc56102dc08c03c231c4a93239b06ae122bd']}


def next_action(case,step,discovery):
    """Business step advances only on assignment, question, answer, read or a report."""
    if step >= 3:
        return linked.TOOLS[step]
    path = tuple(call[1] for call in discovery[step])
    if not path:
        return FIRST_ANSWER if step == 2 else ('list_skills','load_skill')
    # A pre-disclosure rejection spends the optional list slot, never an extra call.
    if step == 2 and path[0] == 'call_tool':
        check(path in (('call_tool',),('call_tool','load_skill')),'correction-path')
        return 'load_skill' if len(path) == 1 else 'answer_child'
    if path == ('list_skills',):
        return 'load_skill'
    if path[0] == 'list_skills':
        path = path[1:]
    if step == 0:
        if path == ('load_skill',):
            return 'list_agents'
        check(path == ('load_skill','list_agents'),'assignment-disclosure')
        return 'detach_task' if case is detached else 'delegate_task'
    check(path == ('load_skill',),'coordination-disclosure')
    return linked.TOOLS[step]


def pair(call, text=None):
    cid,name,args = call
    if text is None:
        text = ('Earlier read was not confirmed.' if name == 'call_tool'
                else 'Prior file result omitted. Read again if needed.')
    if name not in DIRECT and name != 'call_tool':
        name,args = 'call_tool',dict(name=name,arguments=args)
    return [dict(role='assistant',tool_calls=[dict(id=cid,type='function',function=dict(name=name,arguments=args))]),
            dict(role='tool',tool_call_id=cid,content=text)]


def budget(model, case):
    if model == MODEL:
        check(case is linked and linked.POLICY is None, 'gpt-linked-profile')
        return None
    check(model == DEEPSEEK and case in (linked,detached) and linked.POLICY == EXTENDED, 'deepseek-profile')
    return EXTENDED


def admit(body,case,step,state,calls,discovery,texts,read,*,model=DEEPSEEK):
    check(0 < len(body) <= 16384,'request-size')
    run,_ = linked.POSITIONS[step]
    obj = parse(body)
    cap = obj.get('max_completion_tokens')
    check(obj.get('model') == model, 'request-model')
    check(type(cap) is int and cap == completion_limit(model,budget(model,case)), 'request-budget')
    messages = obj['messages']
    menus = GPT_MENUS if model == MODEL else MENUS
    menu = obj | dict(messages=messages[:1])
    check(digest(json.dumps(menu,sort_keys=True).encode())==menus['child' if run%2 else case.EDGE],'menu')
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
        # Exact history equality checks the entire accepted brief in every Analyst
        # request, including the continuation after the native file read.
        linked.check_history(messages,step,calls,state,prompt,read,prior)


def checkpoint(data,case,step,calls,discovery,prior,counts,positions,*,model,missing_question=False):
    texts=[[] for _ in STEPS]
    loads=[GRANTS[case.EDGE][0],
           '8700fe6dce58bfb143b449d47842d5f8deb1269d44add22ee2da6fd0f966c699',
           'ddfced397919f5cacac393e80691e0dc36a147bbcf2b5ae35d8cc54e74ce10f9']
    with closing(sqlite3.connect((data/'agentfletch.db').as_uri()+'?mode=ro',uri=True)) as db:
        db.execute('BEGIN')
        state,read=linked.inspect(db,step,calls,prior,case is detached,discovery=discovery,model=model)
        for run,steps in enumerate(discovery):
            for pos,(cid,name,args) in enumerate(steps):
                row,=db.execute('SELECT Name,CallId,Arguments,Status,Result,StartedUtc,EndedUtc FROM ToolInvocations WHERE RunId=? AND Position=?',
                                (state.runs[run],pos))
                check(row[:2]==(name,cid) and parse(row[2])==args,'discovery-receipt')
                if name == 'call_tool':
                    check((run,pos)==(2,1 if missing_question else 0),'rejection-position')
                    expected = REJECTION
                    if missing_question:
                        check(steps[0][1]=='load_skill','missing-disclosure')
                        # The load result above has already matched the scoped fingerprint.
                        tool, = parse(texts[run][0])['tools']
                        check(tool['name']=='answer_child','answer-disclosure')
                        expected = dict(code='invalid_arguments',executed=False,field='arguments',
                                        expected=parse(tool['jsonSchema']),
                                        hint='Correct arguments to match the declared fields, types and bounds.')
                    texts[run].append(rejected_text(row,cid,expected))
                    continue
                check(row[3]==3,'discovery-status')
                result=parse(row[4])
                check(result['Name']==name and result['Id']==cid and result['Error'] is False,'discovery-result')
                expected={'list_skills':SKILLS,'load_skill':loads[run],'list_agents':GRANTS[case.EDGE][1]}
                check(digest(result['Text'].encode())==expected[name],'disclosure')
                texts[run].append(result['Text'])
        if step<len(linked.POSITIONS):
            run,n=linked.POSITIONS[step]
            n+=len(discovery[run])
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
              for (r,n),count in zip(positions,counts,strict=True)}
    check(receipts=={p.name:parse(p.read_bytes()) for p in data.glob('*.usage')},'usage')
    check(not state.child or not (data/(state.child.lower()+'.thread')).exists(),'child-exposed')
    return state,read,texts


def rejected_text(row,cid,expected=REJECTION):
    _,_,_,status,raw,started,ended=row
    check(started is None and ended is not None and raw is not None,'rejection-settlement')
    result=parse(raw)
    check(status == 2 and result['Name']=='call_tool' and result['Id']==cid
          and result['Error'] is True,'rejection-receipt')
    text = result['Text']
    check(json.dumps(parse(text),sort_keys=True)==json.dumps(expected,sort_keys=True),'rejection-result')
    return text


def proxy_arguments(args, expected, case):
    # These codes leave the controller. Never interpolate provider names or keys.
    check('name' in args, 'proxy-missing-name')
    check('arguments' in args, 'proxy-missing-arguments')
    check(len(args) == 2, 'proxy-unknown-field')
    target = args['name']
    check(isinstance(target, str), 'proxy-name-type')
    check(target.strip(), 'proxy-name-blank')
    check(isinstance(args['arguments'], dict), 'proxy-arguments-type')
    if target != expected:
        # Only the assigning parent was shown two operations in the same load.
        assignment = 'detach_task' if case is detached else 'delegate_task'
        check({expected, target} != {'list_agents', assignment}, 'proxy-out-of-order')
        check(target not in ('list_agents','delegate_task','detach_task','ask_parent','answer_child',
                             'transfer_to_agent','return_to_agent'),
              'proxy-out-of-scope')
        check(target not in NATIVE and target != 'call_tool', 'proxy-native-or-recursive')
        raise ResponseError('proxy-unknown-target')
    return args['arguments']


def validate(raw,name,state,previous=(),*,case=linked):
    allowed = name if isinstance(name,tuple) else (name if name in DIRECT else 'call_tool',)
    proposal=h.response(raw,None if name is None else allowed)
    if name is None:
        verified_report(proposal)
        return proposal
    cid,wire,args=proposal
    check(all(c[0]!=cid for c in previous),'duplicate-call-id')
    if name == FIRST_ANSWER and wire == 'call_tool':
        linked.validate('answer_child',proxy_arguments(args,'answer_child',case),state)
        return cid,wire,args
    if isinstance(name,tuple):
        name=wire
    if wire=='call_tool':
        args=proxy_arguments(args,name,case)
    if name in ('list_skills','list_agents','load_skill'):
        check(args==(dict(skill_id=SKILL) if name=='load_skill' else {}),'discovery-arguments')
    else:
        linked.validate(name,args,state)
        if name in ('delegate_task','detach_task'):
            check(args['brief']['expectedResult'] == REPORT_RULE, 'brief-report-instruction')
    return cid,name,args


def missing_proposal(raw,state,previous):
    # Synthetic fault only. Even a different malformed proposal is out of scope.
    check(len(previous)==1 and previous[0][1:]==('load_skill',dict(skill_id=SKILL)), 'fault-disclosure')
    cid,wire,args = h.response(raw,('call_tool',))
    check(cid=='missing' and all(c[0]!=cid for c in previous),'fault-call-id')
    check(args==dict(name='answer_child',arguments=dict(taskId=state.task.lower(),text=linked.ANSWER)),
          'fault-proposal')
    return cid,wire,args


def script(step, name, data, *, call_id=None, model=DEEPSEEK, omit_question=False):
    args = {}
    if name == 'load_skill':
        args = dict(skill_id=SKILL)
    if name in ('delegate_task','detach_task'):
        args = dict(targetId='Analyst',brief=dict(objective='Ask which environment then read README.md',
            relevantContext='Release checks',priorDecisions='None',constraints='Read only',
            expectedResult=REPORT_RULE))
    if name == 'ask_parent':
        args = dict(text=linked.QUESTION)
    if name == 'answer_child':
        with closing(sqlite3.connect(data/'agentfletch.db')) as db:
            task,question = db.execute('SELECT Task,Question FROM Questions').fetchone()
        args = dict(taskId=task.lower(),questionId=question.lower(),text=linked.ANSWER)
        if omit_question:
            del args['questionId']
    if name == 'read_file':
        args = dict(root='project',path='README.md')
    if name:
        wire,params = (name,args) if name in DIRECT else ('call_tool',dict(name=name,arguments=args))
        delta = dict(tool_calls=[dict(index=0,id=call_id or 'case-'+name,type='function',
                     function=dict(name=wire,arguments=json.dumps(params)))])
    else:
        delta = dict(content='In staging, the dashboard must be open (README.md).' if step == 4 else
                     'README.md: In staging, the dashboard must be open.')
    frame = dict(id='test',model=model,choices=[dict(index=0,delta=delta,
                 finish_reason='tool_calls' if name else 'stop')],
                 usage=dict(prompt_tokens=400,completion_tokens=30,total_tokens=430,
                            prompt_tokens_details=dict(cached_tokens=64)))
    return ('data: '+json.dumps(frame)+'\n\ndata: [DONE]\n\n').encode()


def exercise(build, case, transport=None, *, direct_runs=(), correction=False, model=DEEPSEEK,
             missing_question=False):
    if missing_question:
        check(transport is None and not correction and not direct_runs, 'offline-only')
    require(__debug__)
    policy = budget(model,case)
    env = {k:os.environ[k] for k in ('PATH','HOME','DOTNET_ROOT') if k in os.environ}
    env.update(TEST_REVIEW=case.EDGE, TEST_HYBRID='1')
    settings=dict(AGENTFLETCH_PERSONAL='1',AGENTFLETCH_WORKSPACE='handbook',
                  OLLAMA_API_KEY='fixture-ollama-secret')
    if model == DEEPSEEK:
        env['TEST_DEEPSEEK']='1'
        settings['AGENTFLETCH_REVIEW_BUDGET']=policy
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
                    positions=[]
                    step=0
                    while step<len(linked.POSITIONS):
                        i=len(positions)
                        run,ordinal=linked.POSITIONS[step]
                        n=ordinal+len(discovery[run])
                        check(i<MAX_REQUESTS and n<=STEPS[run],'exchange-limit')
                        fault = missing_question and step==2 and n==2
                        correcting = missing_question and step==2 and n==3
                        if correcting:
                            check([c[1] for c in discovery[2]]==['load_skill','call_tool'],'fault-path')
                            name='answer_child'
                        else:
                            name=next_action(case,step,discovery)
                        with h.gate(i,'preflight'):
                            body=h.packet(rx,16384)
                            prior,read,texts=checkpoint(data,case,step,calls,discovery,prior,counts,positions,model=model,missing_question=missing_question)
                            admit(body,case,step,prior,calls,discovery,texts,read,model=model)
                            if correcting:
                                print('verified invalid_arguments, no answer',flush=True)
                            if step == 2 and discovery[2] and discovery[2][0][1]=='call_tool' and n==2:
                                print('verified skill_not_loaded, no answer',flush=True)
                            check(alive() and deadline-time.monotonic()>=(MAX_REQUESTS-i)*80,'deadline')
                            check(source.read_bytes()==linked.FILES[source.name].encode() and
                                  (data/'agents.json').read_text()==catalog,'fixture')
                        if transport:
                            raw,settled=transport(i,body,deadline,
                                lambda: alive() and prior.release_by-time.monotonic()>=(STEPS[run]-n+1)*80)
                        else:
                            choice=name[1 if run in direct_runs else 0] if isinstance(name,tuple) else name
                            if missing_question and name == FIRST_ANSWER:
                                raw=script(step,'load_skill',data,model=model)
                            elif fault:
                                check(name=='answer_child','fault-step')
                                raw=script(step,name,data,call_id='missing',model=model,omit_question=True)
                            elif correction and name == FIRST_ANSWER:
                                raw=script(step,'answer_child',data,call_id='early',model=model)
                            else:
                                raw=script(step,choice,data,model=model)
                        with h.gate(i,'response'):
                            count=usage(raw,len(body),model=model)
                            if transport:
                                check(count == settled,'settled-usage')
                            check(0 < count['Input'] <= 8192 and
                                  0 < count['Output'] <= completion_limit(model,policy),'usage-budget')
                            value = (missing_proposal(raw,prior,discovery[run]) if fault else
                                     validate(raw,name,prior,discovery[run],case=case))
                            if name is None:
                                prior=prior._replace(reports=prior.reports+(value,))
                                step+=1
                                category='verified report'
                            elif value[1]=='call_tool':
                                category='missing question proposal' if fault else 'premature answer proposal'
                                discovery[run].append(value)
                            elif value[1] in ('list_skills','load_skill','list_agents'):
                                category='direct load' if value[1]=='load_skill' and n==1 else value[1]
                                discovery[run].append(value)
                            else:
                                category=value[1]
                                calls.append(value)
                                step+=1
                            positions.append((run,n))
                            counts.append(count)
                            check(alive() and time.monotonic()<min(prior.release_by,deadline),'late')
                            print(case.EDGE,i+1,len(body),category,flush=True)
                            reply=memoryview(struct.pack('!I',len(raw))+raw)
                            while reply:
                                reply=reply[os.write(tx,reply):]
                    require(browser.wait(timeout=30)==0)
                    checkpoint(data,case,step,calls,discovery,prior,counts,positions,model=model,missing_question=missing_question)
                    thread,view=parse((data/'ui.json').read_bytes())
                    check(thread==prior.parent.lower(),'thread')
                    case.panel(view,prior,prompt=request(case.EDGE))
                    if missing_question or discovery[2][0][1]=='call_tool':
                        print('verified corrected answer and delivery',flush=True)
                    if transport is None:
                        def final_request(packet, index, tools, state, _):
                            admit(packet,case,index,state,tools,discovery,texts,read,model=model)
                        linked.corruptions(data,prior,calls,body,detached=case is detached,
                                           admission=final_request,discovery=discovery,model=model)
        finally:
            os.close(rx)
            os.close(tx)
        # Reopen with the same binding and a strictly offline terminal handler.
        with process(host,env|settings,data) as server:
            h.start(server,port)
            with process(ui+[thread],env,data) as browser:
                require(browser.wait(timeout=40)==0)
            require(not (data/'dispatches').exists())
            checkpoint(data,case,step,calls,discovery,prior,counts,positions,model=model,missing_question=missing_question)
            require(source.read_bytes()==linked.FILES[source.name].encode())
            print('reopened, no redispatch',flush=True)
            return len(positions)


if __name__ == '__main__':
    require(not {'OLLAMA_API_KEY','OPENROUTER_API_KEY'}.intersection(os.environ))
    require(sys.argv[3:] in ([],['--direct'],['--correction'],['--missing-question']))
    exercise(Path(sys.argv[1]).resolve(), {'linked':linked,'detached':detached,'gpt-linked':linked}[sys.argv[2]],
             model=MODEL if sys.argv[2]=='gpt-linked' else DEEPSEEK,
             direct_runs=range(3) if '--direct' in sys.argv else (), correction='--correction' in sys.argv,
             missing_question='--missing-question' in sys.argv)
