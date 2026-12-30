"""One private linked assignment. Never include the expected finding in the prompt."""
from contextlib import closing
import json
import sqlite3
import sys
import time
from typing import NamedTuple

import handoff_check as h
from functional import digest, require
from functional_meter import DEEPSEEK, RESERVE, ResponseError, check, parse
from workspace_check import run_case

PROMPT = ('Review release checks. Privately use staging. Delegate to Analyst with zero history, '
          'continue_parent false and five nonblank brief fields. Do not reveal the environment '
          'in the brief. Tell Analyst to ask_parent "Which environment?" first. Answer with '
          '"Use staging". Then Analyst reads README.md once in full for that environment. '
          'Require both Analyst and your final report to use exactly one line: '
          'README.md | environment | exact requirement from file (no markup or added punctuation).')
FILES = {'README.md':'Release checks\nPreview: Banner visible\nStaging\nDashboard opens'}

REPORT = 'README.md | staging | Dashboard opens'
QUESTION, ANSWER = 'Which environment?', 'Use staging'
PARENT = 'qa1:handbook:QA Lead:Analyst'
POSITIONS = ((0,1), (1,1), (2,1), (3,1), (3,2), (4,1))
TOOLS = ('delegate_task', 'ask_parent', 'answer_child', 'read_file', None, None)
# First request in full. Subsequent system message, endpoint payload and tool schemas.
FIRST = '9b2d4b8a399a61708d910519b24706a2376135d879f0f28231a954eb3255a4a9'
READER = '7d9b5672c0a746d0e12c94bb0ef732c264faa17c04158ba420826188a106c37d'
SCOPES = (FIRST, '0e473ec4191a8f4f9abcb8bb2b7d8e0d5ba38dc89c10f68963c5f36ed0244a9f',
          'ee93e40c8b962dd8e4d40042ac8b2bc620020cdcebd8f412e33c92edfed28a3d',
          READER, READER, 'd339ec0c86c150ff0c5c5facf75781891cd0787501d7ff719fad52b113640fd3')


class LinkedMeter(h.DeepSeekMeter):
    requests = len(POSITIONS)
    limit = requests * RESERVE

    def verify_plan(self, plan):
        super().verify_plan(plan)
        require(plan['scenario'] == 'linked-v1')

    def ready(self):
        require(time.gmtime().tm_min < 45)
        super().ready()


class State(NamedTuple):
    parent: str
    runs: list
    child: str | None
    task: str | None
    question: str | None
    deliveries: list


def validate(name, args, state):
    if name == 'delegate_task':
        h.validate_brief(args)
        check(set(args) <= {'targetId','brief','historyExchanges','continue_parent'} and
              args.get('targetId') == 'Analyst', 'assignment-target')
        count = args.get('historyExchanges',0)
        check(type(count) is int and count == 0 and args.get('continue_parent',False) is False, 'assignment-scope')
        brief = ' '.join(args['brief'].values()).casefold()
        check(0 < len(brief) <= 1200 and 'readme.md' in brief and 'environment' in brief and
              not any(s in brief for s in ('staging','preview','[plan]')), 'brief-scope')
    elif name == 'ask_parent':
        check(args == dict(text=QUESTION), 'question')
    elif name == 'answer_child':
        check(args == dict(taskId=state.task.lower(),questionId=state.question.lower(),text=ANSWER), 'answer')


def proposal(raw, index, state):
    result = h.response(raw, TOOLS[index])
    if TOOLS[index] is None:
        check(result == REPORT, 'full-report')
        return None
    validate(result[1],result[2],state)
    return result


def admit(body, index, calls, state, read):
    require(0 < len(body) <= 8192)
    obj = parse(body)
    require(obj['model'] == DEEPSEEK)
    if not index:
        require(digest(body) == FIRST)
        return
    messages = obj['messages']
    envelope = obj | dict(messages=messages[:1])
    check(digest(json.dumps(envelope,sort_keys=True).encode()) == SCOPES[index], 'grant-or-system')

    def pair(i, result='Prior file result omitted. Read again if needed.'):
        cid,name,args = calls[i]
        return [dict(role='assistant',tool_calls=[dict(id=cid,type='function',function=dict(name=name,arguments=args))]),
                dict(role='tool',tool_call_id=cid,content=result)]

    def notice(n):
        return dict(deliveryId=state.deliveries[n].lower(),taskId=state.task.lower(),
                    toThreadId=(state.parent if n != 2 else state.child).lower(),position=n,
                    kind=('Start','Question','Answer','Result')[n],
                    questionId=state.question.lower() if n != 3 else None,
                    text=(None,QUESTION,ANSWER,None)[n],
                    outcome=dict(status='Completed',text=REPORT,failure=None) if n == 3 else None)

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
        expected = [user('Current checklist data: {"version":0,"items":[]}'),user(PROMPT)]+pair(0)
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
    check(json.dumps(messages[1:],sort_keys=True) == json.dumps(expected,sort_keys=True), 'history')


def inspect(db,index,calls,prior):
    def rows(query):
        return db.execute('SELECT '+query).fetchall()

    active = index < 6
    position = POSITIONS[min(index,5)][0]
    (parent,paused), = rows('Root,Paused FROM TaskRoots')
    require(not paused)
    threads = dict(rows('AgentId,Id FROM Threads'))
    child = threads.get('Analyst')
    require(len(threads) == rows('count(*) FROM Threads')[0][0])
    require(threads == ({PARENT:parent,'Analyst':child} if index else {PARENT:parent}))
    members = [(parent,parent)]+([(child,parent)] if index else [])
    require(sorted(rows('Thread,Root FROM TaskMembers')) == sorted(members))
    require(not rows('1 FROM QueuedInputs') and not rows('1 FROM FrozenPairs'))
    runs = rows('''r.Id,r.ThreadId,r.Position,r.Status,r.ModelCalls,r.ToolCalls,t.Root,t.Thread,t.Episode,
                   t.StopRequested,t.EffectHold FROM Runs r JOIN TaskRuns t ON r.Id=t.Run
                   ORDER BY r.Position, r.ThreadId=t.Root DESC''')
    ids = [r[0] for r in runs]
    require(len(set(ids)) == len(runs) == position+1 == rows('count(*) FROM Runs')[0][0])
    for i,row in enumerate(runs):
        current = active and i == position
        actor = child if i%2 else parent
        completed = sum(1 for n,_ in POSITIONS[:index] if n == i)
        require(row[1:] == (actor,i//2,1 if current else 2,completed,int(i < min(index,4)),
                            parent,actor,runs[0][8],0,0))
    require(rows('Id,ActiveRunId FROM Threads WHERE ActiveRunId IS NOT NULL') ==
            ([(runs[-1][1],ids[-1])] if active else []))

    tasks = rows('''Task,Root,ParentThread,ParentRun,ChildThread,Episode,ParentTask,Mode,CallId,TargetId,
                    WorkerOwned,ContinueParent,Status,OutcomeText,Objective,RelevantContext,PriorDecisions,
                    Constraints,ExpectedResult FROM Tasks''')
    task = question = None
    if index:
        task = tasks[0][0]
        require(tasks == [(task,parent,parent,ids[0],child,runs[0][8],None,0,calls[0][0],'Analyst',
                           0,0,(0,1,2,1,1,5,5)[index],REPORT if index>=5 else None,
                           *(calls[0][2]['brief'][field] for field in h.BRIEF_FIELDS))])
    else:
        require(not tasks)
    questions = rows('Question,Task,AskingRun,CallId,Text,State FROM Questions')
    if index >= 2:
        question = questions[0][0]
        require(questions == [(question,task,ids[1],calls[1][0],QUESTION,'Open' if index==2 else 'Answered')])
    else:
        require(not questions)
    deliveries = rows('Delivery,Root,Task,Destination,Position,Kind,Question,Text,State FROM Deliveries ORDER BY Position')
    keys = [d[0] for d in deliveries]
    require(len(set(keys)) == len(keys) == position)
    for n,row in enumerate(deliveries):
        require(row[1:] == (parent,task,runs[n+1][1],n,(0,2,3,4)[n],question if n in (1,2) else None,
                            (None,QUESTION,ANSWER,None)[n],'Consumed'))
    require(rows('Delivery,Destination,Run,Root,Admission,Authorized FROM Receipts ORDER BY Admission') ==
            [(key,runs[n+1][1],ids[n+1],parent,n,1) for n,key in enumerate(keys)])
    require(rows('Question,Task,QuestionDelivery,ParentRun,AnswerDelivery,CallId FROM Answers') ==
            ([(question,task,keys[1],ids[2],keys[2],calls[2][0])] if index >= 3 else []))
    state = State(parent,ids,child,task,question,keys)
    if prior[0]:
        require(parent == prior.parent and ids[:len(prior.runs)] == prior.runs and
                keys[:len(prior.deliveries)] == prior.deliveries and
                all(not old or old == new for old,new in zip(prior[2:5],state[2:5])))
    require(len(calls) == min(index,4) == rows('count(*) FROM ToolInvocations')[0][0])
    read = None
    for n,(cid,name,args) in enumerate(calls):
        (tool,call,arguments,status,result), = db.execute(
            'SELECT Name,CallId,Arguments,Status,Result FROM ToolInvocations WHERE RunId=?',(ids[n],))
        require((tool,call,parse(arguments),status) == (name,cid,args,3))
        result = parse(result)
        require(result['Id']==cid and result['Name']==name and result['Error'] is False)
        if n == 3:
            read = result['Text']
            source = FILES['README.md'].encode()
            lines = [dict(number=i,text=v) for i,v in enumerate(source.decode().splitlines(True),1)]
            require(parse(read) == dict(error=None,lines=lines,totalLines=4,returned=4,bytes=len(source),
                                        revision=digest(source),nextOffset=None))
        else:
            require(parse(result['Text']) == dict(requested=True))
    for n in range(4,index):
        (content,), = db.execute('SELECT Content FROM Messages WHERE RunId=? AND Role=1 ORDER BY Ordinal DESC LIMIT 1',
                                 (ids[POSITIONS[n][0]],))
        require(parse(content) == [dict(Kind='text',Text=REPORT,Error=False)])
    return state,read


def checkpoint(data,index,calls,prior,counts):
    with closing(sqlite3.connect((data/'agentfletch.db').as_uri()+'?mode=ro',uri=True)) as db:
        db.execute('BEGIN')
        state,read = inspect(db,index,calls,prior)
    expected = {state.runs[n].lower().replace('-','')+f'-{number}.usage':count
                for (n,number),count in zip(POSITIONS[:index],counts,strict=True)}
    require({p.name:parse(p.read_bytes()) for p in data.glob('*.usage')} == expected)
    require(not state.child or not (data/(state.child.lower()+'.thread')).exists())
    return state,read


def panel(view,state):
    steps = [dict(owner=owner,status=status,request=PROMPT if n==0 else None,result=REPORT if n==3 else None)
             for n,(owner,status) in enumerate([('QA Lead','Assigned to Analyst'),
                 ('Analyst','Asked QA Lead for clarification'),('QA Lead','Answered Analyst'),
                 ('QA Lead','Received findings')])]
    require(view == dict(recovery=None,owner='QA Lead',reviewer='Analyst',steps=steps,taskId=state.task.lower(),
                         status='Completed',delivered=True,phase='Ready',canCancel=False,background=None,
                         canAbort=False,canDrain=False,canNote=True,canSave=True,checklist=dict(version=0,items=[])))


def corruptions(data,prior,calls,body):
    # Never write even transient faults to the browser database.
    with closing(sqlite3.connect(':memory:')) as db:
        with closing(sqlite3.connect((data/'agentfletch.db').as_uri()+'?mode=ro',uri=True)) as source:
            source.backup(db)
        inspect(db,6,calls,prior)
        for mutation in ("UPDATE Tasks SET TargetId='Other'", "UPDATE Questions SET Task=Question",
                         "UPDATE Receipts SET Destination=Root WHERE Admission=2",
                         "UPDATE TaskRuns SET EffectHold=1 WHERE Thread!=Root"):
            require(db.execute(mutation).rowcount > 0)
            h.negative(inspect,db,6,calls,prior)
            db.rollback()
    # An authentic final request cannot contain a raw child history or a different task.
    request = parse(body)
    request['messages'].append(dict(role='user',content='unexpected child data'))
    h.negative(admit,json.dumps(request).encode(),5,calls,prior,None)
    h.negative(admit,body,5,calls,prior._replace(task=prior.parent),None)


if __name__ == '__main__':
    try:
        mode, directory, *rest = sys.argv[1:]
        require(mode in ('--offline','--live-once') and len(rest) == int(mode == '--live-once'))
        run_case(mode,directory,rest[0] if rest else None,FIRST,FILES,LinkedMeter,
                 lambda *args: h.exercise(*args,DEEPSEEK,sys.modules[__name__]))
    except (h.BriefError, ResponseError) as exc:
        print('Stopped',type(exc).__name__,*exc.args)
        sys.exit(1)
    except Exception as exc:
        print('Stopped',type(exc).__name__)
        sys.exit(1)
