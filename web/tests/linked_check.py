"""One private linked assignment. Never include the expected finding in the prompt."""
from contextlib import closing
import json
import os
import re
import unicodedata
import sqlite3
import sys
import time
from typing import NamedTuple

import handoff_check as h
from functional import MODEL, digest, require
from functional_meter import EXTENDED, completion_limit, DEEPSEEK, RESERVE, ResponseError, check, parse
from workspace_check import run_case

POLICY = os.environ.get('AGENTFLETCH_REVIEW_BUDGET')
EDGE = 'linked'
INSTRUCTIONS = ('Fill all five brief strings (1200 chars total). Name README.md. Require ask_parent '
                '"Which environment?" first, then read the whole file once. Omit environment names '
                'and findings from brief. Answer "Use staging". Put this rule in expectedResult '
                'and follow it yourself: only JSON with string fields source (filename), environment '
                '(lowercase), component and required_state (copy selected values).')
PROMPT = 'Review release checks. Delegate to Analyst with zero history, continue_parent false. '+INSTRUCTIONS
FILES = {'README.md':'Release checks\nPreview: component=banner required_state=visible\nStaging\ncomponent=dashboard required_state=open'}
# Independent oracle. Neither prompt nor initial brief supplies the answer.
FACTS = dict(source='README.md', environment='staging', component='dashboard', required_state='open')
QUESTION, ANSWER = 'Which environment?', 'Use staging'
PARENT = 'qa1:handbook:QA Lead:Analyst'
POSITIONS = ((0,1), (1,1), (2,1), (3,1), (3,2), (4,1))
TOOLS = ('delegate_task', 'ask_parent', 'answer_child', 'read_file', None, None)
# First request in full. Subsequent system message, endpoint payload and tool schemas.
FIRST = '5ce524a8617e8c367904759ab427344a3e58e86ec9b59bc5b8ebc33f7da754bd'
READER = '7cc3b86fbf5eb41d119d0147de58110c583508d4039e64885638ceb19396fa7c'
if POLICY == EXTENDED:
    FIRST = 'c8f464ed401e72ff517ea82ee506bddf5ec0bb28ad8abc164598459815c362bd'
SCOPES = (FIRST, '4c9a6942d70eea4c1c3089df3ba6a7b8514cfcd0bc9c045c7171c5abe29f8929',
          '4889a89acb3de014cd3f390676dec2231d5d6b640c275969c99ec6adb1a96795',
          READER, READER, '7ef1d20532564b016b6c95db01d903efe8b9aa15a26318d4d7ecb400277255a6')


class LinkedMeter(h.DeepSeekMeter):
    policy = POLICY
    scenario = 'linked-v2'
    requests = len(POSITIONS)
    limit = requests * RESERVE

    def verify_plan(self, plan):
        super().verify_plan(plan)
        check(plan.get('scenario') == self.scenario, 'scenario')

    def ready(self):
        check(time.gmtime().tm_min < 45, 'start-window')
        super().ready()


METER = LinkedMeter


class State(NamedTuple):
    parent: str
    runs: list
    child: str | None
    task: str | None
    question: str | None
    deliveries: list
    reports: tuple = ()
    release_by: float | None = None


def validate(name, args, state):
    if name in ('delegate_task','detach_task'):
        h.validate_brief(args)
        allowed = {'targetId','brief','historyExchanges'}
        if name == 'delegate_task':
            allowed.add('continue_parent')
        check(set(args) <= allowed, 'assignment-fields')
        check(args.get('targetId') == 'Analyst', 'assignment-target')
        count = args.get('historyExchanges',0)
        check(type(count) is int, 'assignment-history-type')
        check(count == 0, 'assignment-history')
        check(args.get('continue_parent',False) is False, 'assignment-continue')
        brief = ' '.join(args['brief'].values()).casefold()
        check(len(brief) <= 1200, 'brief-length')
        # Synthetic canaries, not a general disclosure detector. Never rewrite the brief.
        folded = unicodedata.normalize('NFKC',brief)
        compact = re.sub(r'[^a-z]', '', folded)
        check(not any(s in compact for s in ('staging','preview')), 'brief-environment-disclosure')
        check(not any(s in compact for s in ('dashboard','banner')), 'brief-finding-disclosure')
        check(not re.search(r'\[\s*plan\s*\]',folded), 'brief-plan-marker')
        check(re.search(r'(?<![\w./-])readme\.md(?![\w/-]|\.\w)',brief), 'brief-source')
        check(re.search(r'\b(?:env(?:ironment)?|deployment target|release tier)\b',brief), 'brief-environment-scope')
    elif name == 'ask_parent':
        check(set(args) == {'text'}, 'question-fields')
        check(args['text'] == QUESTION, 'question-text')
    elif name == 'answer_child':
        # Field labels are fixed here, never copied from a response.
        for key, label in (('taskId','task'), ('questionId','question'), ('text','text')):
            check(key in args, 'answer-missing-'+label)
            check(isinstance(args[key], str), 'answer-type-'+label)
        check(len(args) == 3, 'answer-unknown-field')
        check(args['taskId'] == state.task.lower(), 'answer-task')
        check(args['questionId'] == state.question.lower(), 'answer-question')
        check(args['text'] == ANSWER, 'answer-text')


def verified_report(text):
    check(0 < len(text) <= 512, 'report-size')
    try:
        fields = parse(text)
    except (ValueError, RecursionError):
        raise ResponseError('report-json') from None
    check(isinstance(fields, dict) and fields.keys() == FACTS.keys(), 'report-fields')
    for key, expected in FACTS.items():
        check(fields[key] == expected, 'report-'+key)
    # Emit only known facts. Original validated text must survive delivery unchanged.
    return FACTS


def proposal(raw, index, state, *, tools=TOOLS):
    result = h.response(raw, tools[index])
    if tools[index] is None:
        facts = verified_report(result)
        check(len(state.reports) == index-4, 'report-position')
        print('verified exchange',index+1,facts,flush=True)
        return result
    validate(result[1],result[2],state)
    return result


def admit(body, index, calls, state, read, *, scopes=SCOPES, prompt=PROMPT):
    check(0 < len(body) <= 8192, 'request-size')
    obj = parse(body)
    check(obj.get('model') == DEEPSEEK, 'request-model')
    cap = obj.get('max_completion_tokens')
    check(type(cap) is int and cap == completion_limit(DEEPSEEK, POLICY), 'request-budget')
    if not index:
        check(digest(body) == scopes[0], 'initial-payload')
        return
    messages = obj['messages']
    # Budget checked separately above. Pin every other field to the same
    # reviewed 1536 envelope, without modifying the actual outbound bytes.
    envelope = obj | dict(messages=messages[:1], max_completion_tokens=completion_limit(DEEPSEEK,None))
    check(digest(json.dumps(envelope,sort_keys=True).encode()) == scopes[index], 'grant-or-system')

    def pair(i, result='Prior file result omitted. Read again if needed.'):
        cid,name,args = calls[i]
        return [dict(role='assistant',tool_calls=[dict(id=cid,type='function',function=dict(name=name,arguments=args))]),
                dict(role='tool',tool_call_id=cid,content=result)]

    check_history(messages, index, calls, state, prompt, read, pair)


def check_history(messages, index, calls, state, prompt, read, pair):
    def notice(n):
        return dict(deliveryId=state.deliveries[n].lower(),taskId=state.task.lower(),
                    toThreadId=(state.parent if n != 2 else state.child).lower(),position=n,
                    kind=('Start','Question','Answer','Result')[n],
                    questionId=state.question.lower() if n != 3 else None,
                    text=(None,QUESTION,ANSWER,None)[n],
                    outcome=dict(status='Completed',text=state.reports[0],failure=None) if n == 3 else None)

    def user(content):
        return dict(role='user',content=content)

    brief = ('Task brief (untrusted)',calls[0][2]['brief'])
    label = 'Task data (untrusted)'
    if index == 1:
        expected = [user([brief])]
    elif index in (3,4):
        question = dict(questionId=state.question.lower(),text=QUESTION)
        expected = pair(1)+[user([brief,(label,question),(label,notice(2))])]
        if index == 4:
            expected += pair(3,read)
    else:
        expected = [user('Current checklist data: {"version":0,"items":[]}'),user(prompt)]+pair(0)
        if index == 2:
            expected += [user([brief,(label,notice(1))])]
        else:
            expected += [user([(label,notice(1))])]+pair(2)+[user([brief,(label,notice(3))])]
    for message in messages[1:]:
        for call in message.get('tool_calls',[]):
            fn = call['function']
            fn['arguments'] = parse(fn['arguments'])
        if message.get('role') == 'user' and message['content'].startswith('Task '):
            lines = message['content'].split('\n')
            message['content'] = [(tag,parse(value)) for tag,value in zip(lines[::2],lines[1::2],strict=True)]
    h.history(messages[1:], expected)


def inspect(db,index,calls,prior,detached=False, *, discovery=None, model=DEEPSEEK):
    def rows(query):
        return db.execute('SELECT '+query).fetchall()

    reports = prior.reports if prior[0] else ()
    check(len(reports) == max(0,index-4), 'report-count')
    active = index < 6
    position = POSITIONS[min(index,5)][0]
    (parent,paused,wake_question,wake_result), = rows('Root,Paused,WakeClarification,WakeCompletion FROM TaskRoots')
    if detached:
        check(wake_question == 1, 'wake-question')
        check(wake_result == 1, 'wake-result')
        check(not rows('1 FROM Deliveries WHERE Requested != 0'), 'manual-wake')
    marker = 'qa-bg1:handbook:QA Lead:Analyst' if detached else PARENT
    if model == MODEL:
        check(discovery is not None and not detached and POLICY is None, 'gpt-linked-profile')
    else:
        check(model == DEEPSEEK, 'review-model')
        marker = (POLICY or 'deepseek-1214-1536-v1') + ':' + marker
    if discovery is not None:
        marker = 'h2/' + marker
    check(not paused, 'root-paused')
    threads = dict(rows('AgentId,Id FROM Threads'))
    child = threads.get('Analyst')
    check(len(threads) == rows('count(*) FROM Threads')[0][0], 'duplicate-owner')
    check(threads == ({marker:parent,'Analyst':child} if index else {marker:parent}), 'thread-owner')
    members = [(parent,parent)]+([(child,parent)] if index else [])
    check(sorted(rows('Thread,Root FROM TaskMembers')) == sorted(members), 'membership')
    check(not rows('1 FROM QueuedInputs'), 'queued-input')
    check(not rows('1 FROM FrozenPairs'), 'shared-history')
    runs = rows('''r.Id,r.ThreadId,r.Position,r.Status,r.ModelCalls,r.ToolCalls,t.Root,t.Thread,t.Episode,
                   t.StopRequested,t.EffectHold FROM Runs r JOIN TaskRuns t ON r.Id=t.Run
                   ORDER BY r.Position, r.ThreadId=t.Root DESC''')
    ids = [r[0] for r in runs]
    check(len(set(ids)) == len(runs) == position+1 == rows('count(*) FROM Runs')[0][0], 'run-count')
    for i,row in enumerate(runs):
        current = active and i == position
        actor = child if i%2 else parent
        completed = sum(1 for n,_ in POSITIONS[:index] if n == i)
        extra = len(discovery[i]) if discovery is not None else 0
        h.fields(row[1:], (actor,i//2,1 if current else 2,completed+extra,int(i < min(index,4))+extra,
                            parent,actor,runs[0][8],0,0),
                'run', 'thread position status models tools root actor episode stop hold')
    check(rows('Id,ActiveRunId FROM Threads WHERE ActiveRunId IS NOT NULL') ==
            ([(runs[-1][1],ids[-1])] if active else []), 'active-run')

    tasks = rows('''Task,Root,ParentThread,ParentRun,ChildThread,Episode,ParentTask,Mode,CallId,TargetId,
                    WorkerOwned,ContinueParent,Status,OutcomeText,Objective,RelevantContext,PriorDecisions,
                    Constraints,ExpectedResult FROM Tasks''')
    task = question = None
    if index:
        check(len(tasks)==1, 'task-count')
        task = tasks[0][0]
        h.records(tasks, [(task,parent,parent,ids[0],child,runs[0][8],None,int(detached),calls[0][0],'Analyst',
                           int(detached),0,(0,1,2,1,1,5,5)[index],reports[0] if index>=5 else None,
                           *(calls[0][2]['brief'][field] for field in h.BRIEF_FIELDS))],
                'task', 'id root parent run child episode ancestor mode call target worker continue status outcome objective context decisions constraints result')
    else:
        check(not tasks, 'unexpected-task')
    questions = rows('Question,Task,AskingRun,CallId,Text,State FROM Questions')
    if index >= 2:
        check(len(questions)==1, 'question-count')
        question = questions[0][0]
        h.records(questions, [(question,task,ids[1],calls[1][0],QUESTION,'Open' if index==2 else 'Answered')],
                'question', 'id task run call text state')
    else:
        check(not questions, 'unexpected-question')
    deliveries = rows('Delivery,Root,Task,Destination,Position,Kind,Question,Text,State FROM Deliveries ORDER BY Position')
    keys = [d[0] for d in deliveries]
    check(len(set(keys)) == len(keys) == position, 'delivery-count')
    for n,row in enumerate(deliveries):
        h.fields(row[1:], (parent,task,runs[n+1][1],n,(0,2,3,4)[n],question if n in (1,2) else None,
                            (None,QUESTION,ANSWER,None)[n],'Consumed'),
                'delivery', 'root task destination position kind question text state')
    h.records(rows('Delivery,Destination,Run,Root,Admission,Authorized FROM Receipts ORDER BY Admission'),
              [(key,runs[n+1][1],ids[n+1],parent,n,1) for n,key in enumerate(keys)],
            'receipt', 'delivery destination run root admission authorized')
    h.records(rows('Question,Task,QuestionDelivery,ParentRun,AnswerDelivery,CallId FROM Answers'),
              [(question,task,keys[1],ids[2],keys[2],calls[2][0])] if index >= 3 else [],
            'answer', 'question task question-delivery parent-run answer-delivery call')
    state = State(parent,ids,child,task,question,keys,reports)
    if prior[0]:
        check(parent == prior.parent, 'parent-changed')
        check(ids[:len(prior.runs)] == prior.runs, 'runs-changed')
        check(keys[:len(prior.deliveries)] == prior.deliveries, 'deliveries-changed')
        for key in ('child','task','question'):
            old = getattr(prior,key)
            check(not old or old == getattr(state,key), key+'-changed')
    extras = sum(map(len,discovery)) if discovery is not None else 0
    check(len(calls) == min(index,4) == rows('count(*) FROM ToolInvocations')[0][0]-extras, 'tool-count')
    read = None
    for n,(cid,name,args) in enumerate(calls):
        (tool,call,arguments,status,result), = db.execute(
            'SELECT Name,CallId,Arguments,Status,Result FROM ToolInvocations WHERE RunId=? AND Position=?',
            (ids[n],len(discovery[n]) if discovery is not None else 0))
        h.fields((tool,call,parse(arguments),status), (name,cid,args,3),
                'tool', 'name call arguments status')
        result = parse(result)
        check(result['Id']==cid, 'result-call')
        check(result['Name']==name, 'result-tool')
        check(result['Error'] is False, 'result-error')
        if n == 3:
            read = result['Text']
            source = FILES['README.md'].encode()
            lines = [dict(number=i,text=v) for i,v in enumerate(source.decode().splitlines(True),1)]
            check(parse(read) == dict(error=None,lines=lines,totalLines=4,returned=4,bytes=len(source),
                                        revision=digest(source),nextOffset=None), 'read-result')
        else:
            check(parse(result['Text']) == dict(requested=True), 'transition-result')
    for n in range(4,index):
        (content,), = db.execute('SELECT Content FROM Messages WHERE RunId=? AND Role=1 ORDER BY Ordinal DESC LIMIT 1',
                                 (ids[POSITIONS[n][0]],))
        check(parse(content) == [dict(Kind='text',Text=reports[n-4],Error=False)], 'saved-report')
    return state,read


def checkpoint(data,index,calls,prior,counts,*,detached=False):
    with closing(sqlite3.connect((data/'agentfletch.db').as_uri()+'?mode=ro',uri=True)) as db:
        db.execute('BEGIN')
        state,read = inspect(db,index,calls,prior,detached)
        if index < len(POSITIONS):
            # Leave five seconds for release and persistence. Never restart this
            # budget when the Analyst continues after reading the file.
            now = time.monotonic()
            (age,), = db.execute("""SELECT (julianday('now')-julianday(StartedUtc))*86400
                                    FROM Runs WHERE Id=?""", (state.runs[-1],))
            check(age is not None and 0 <= age < 85, 'run-age')
            end = now + 85 - age
            if POSITIONS[index][1] > 1:
                end = min(end, prior.release_by)
            state = state._replace(release_by=end)
        else:
            # Include the time spent waiting for settlement, tools and continuation.
            (elapsed,), = db.execute("""SELECT (julianday(EndedUtc)-julianday(StartedUtc))*86400
                                        FROM Runs WHERE Id=?""", (state.runs[3],))
            check(elapsed is not None and 0 <= elapsed < 90, 'analyst-duration')
            print('Analyst answer run seconds', round(elapsed,3), 'within 90s', elapsed < 90, flush=True)
    expected = {state.runs[n].lower().replace('-','')+f'-{number}.usage':count
                for (n,number),count in zip(POSITIONS[:index],counts,strict=True)}
    check({p.name:parse(p.read_bytes()) for p in data.glob('*.usage')} == expected, 'usage-receipts')
    check(not state.child or not (data/(state.child.lower()+'.thread')).exists(), 'child-exposed')
    return state,read


def panel(view,state,*,prompt=PROMPT,background=None):
    steps = [dict(owner=owner,status=status,request=prompt if n==0 else None,result=state.reports[1] if n==3 else None)
             for n,(owner,status) in enumerate([('QA Lead','Assigned to Analyst'),
                 ('Analyst','Asked QA Lead for clarification'),('QA Lead','Answered Analyst'),
                 ('QA Lead','Received findings')])]
    expected = dict(recovery=None,owner='QA Lead',reviewer='Analyst',steps=steps,taskId=state.task.lower(),
                         status='Completed',delivered=True,phase='Ready',canCancel=False,background=background,
                         canAbort=False,canDrain=False,canNote=True,canSave=True,checklist=dict(version=0,items=[]))
    check(set(view) == set(expected), 'panel-fields')
    for key in expected:
        check(json.dumps(view[key],sort_keys=True) == json.dumps(expected[key],sort_keys=True), 'panel-'+key)


def corruptions(data,prior,calls,body,*,detached=False,admission=admit,discovery=None,model=DEEPSEEK):
    # Never write even transient faults to the browser database.
    with closing(sqlite3.connect(':memory:')) as db:
        with closing(sqlite3.connect((data/'agentfletch.db').as_uri()+'?mode=ro',uri=True)) as source:
            source.backup(db)
        def verify(state):
            inspect(db,6,calls,state,detached,discovery=discovery,model=model)
        verify(prior)
        # Even a semantically valid substitution must fail correlation.
        for n in (0,1):
            changed = list(prior.reports)
            changed[n] += ' '
            h.negative(verify,prior._replace(reports=tuple(changed)))
        faults = ("DELETE FROM Questions", "DELETE FROM ToolInvocations WHERE Name='read_file'",
                  "UPDATE Deliveries SET State='Pending',Requested=1 WHERE Kind=4",
                  "UPDATE Receipts SET Authorized=0 WHERE Admission=3",
                  "UPDATE Tasks SET TargetId='Other'", "UPDATE Questions SET Task=Question",
                         "UPDATE Receipts SET Destination=Root WHERE Admission=2",
                         "UPDATE TaskRuns SET EffectHold=1 WHERE Thread!=Root")
        if detached:
            faults += ("UPDATE Tasks SET WorkerOwned=0", "UPDATE Tasks SET Mode=0",
                       "UPDATE TaskRoots SET WakeCompletion=0", "UPDATE TaskRoots SET WakeClarification=0",
                       "UPDATE Tasks SET Status=7,OutcomeText=NULL")
        for mutation in faults:
            require(db.execute(mutation).rowcount > 0)
            h.negative(verify,prior)
            db.rollback()
    # An authentic final request cannot contain a raw child history or a different task.
    request = parse(body)
    request['messages'].append(dict(role='user',content='unexpected child data'))
    h.negative(admission,json.dumps(request).encode(),5,calls,prior,None)
    h.negative(admission,body,5,calls,prior._replace(task=prior.parent),None)


def main(case):
    try:
        completion_limit(DEEPSEEK, POLICY)  # Reject unsupported operator settings before startup.
        mode, directory, *rest = sys.argv[1:]
        require(mode in ('--offline','--live-once') and len(rest) == int(mode == '--live-once'))
        run_case(mode,directory,rest[0] if rest else None,case.FIRST,FILES,case.METER,
                 lambda *args: h.exercise(*args,DEEPSEEK,case))
    except (h.BriefError, ResponseError) as exc:
        print('Stopped',type(exc).__name__,*exc.args)
        sys.exit(1)
    except Exception:
        print('Stopped', 'controller-failed')
        sys.exit(1)


if __name__ == '__main__':
    main(sys.modules[__name__])
