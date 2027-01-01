"""No browser, secrets, or provider calls."""
import json
import unittest
from unittest.mock import Mock, patch
from urllib.error import HTTPError
from urllib.request import HTTPSHandler
from contextlib import redirect_stdout
from io import StringIO
from functional_meter import D, Meter, reconcile, managed_proxy, digest, exchange, USAGE, BALANCE, COMPLETION
from reopen import mock, usage, continuation, main, UPDATE
from tempfile import TemporaryDirectory
from pathlib import Path
from rubric import Evidence, Outcome, facts, review

BEFORE = ('hour',(0,)*5,{},D(1))


def state(receipts, cost, debit=None):
    totals = (len(receipts), *map(sum,zip(*receipts)), D(cost))
    return ('hour',totals,{},D(1)-D(debit if debit is not None else cost))


class WorkspaceStages(unittest.TestCase):
    def test_only_a_read_checklist_and_exact_editor_response(self):
        import workspace_stages as w
        read = w.proposal(w.scripted(2), [], False)
        todo = w.proposal(w.scripted(3), [read], False)
        self.assertIsNone(w.proposal(w.scripted(4), [read,todo], False))
        self.assertIsNone(w.proposal(w.scripted(5), [read,todo], True))
        for raw, calls, editing in [(w.scripted(3), [], False), (w.scripted(2), [read], False),
                (w.scripted(0), [read,todo], True), (w.scripted(2), [read,todo], False),
                (w.scripted(3).replace(b"opens", b"fails"), [read], False),
                (w.scripted(5).replace(b"opens", b"fails"), [read,todo], True)]:
            with self.assertRaises(ValueError):
                w.proposal(raw, calls, editing)

    def test_editor_stop_reasons_do_not_disclose_fields_or_values(self):
        import workspace_stages as w
        marker = 'private-synthetic-marker'
        def encoded(text):
            return json.dumps(dict(text=text))

        valid = encoded(w.AFTER)
        w.editor_text(valid.ljust(8192))
        for raw, reason in [
            (valid.ljust(8193), 'size'), ('{"text":', 'json'), ('{"text": NaN}', 'json'),
            ('{"text":"x","te\\u0078t":"y"}', 'duplicate-field'), ('[]', 'expected-object'),
            ('{}', 'empty-object'), (json.dumps({marker: marker}), 'text-missing'),
            (json.dumps(dict(text=w.AFTER) | {marker: marker}), 'extra-field'),
            ('{"text":null}', 'text-expected-string'), (encoded([marker]), 'text-expected-string'),
            (encoded('  '), 'text-blank'), (encoded('a'*2049), 'text-size'),
            (encoded(w.AFTER.replace('\n','\r\n')), 'text-encoding'),
            (encoded(w.BEFORE), 'text-unchanged'), (encoded(w.AFTER.rstrip()), 'text-final-newline'),
            (encoded(w.AFTER+marker), 'text-line-count'),
            (encoded(w.AFTER.replace('Staging',marker)), 'text-surrounding'),
            (encoded(w.AFTER.replace('opens',marker)), 'text-replacement')
        ]:
            frame = w.scripted(5).replace(json.dumps(valid).encode(), json.dumps(raw).encode())
            with self.assertRaises(w.ResponseError) as caught, w.gate(3, 'release'):
                w.proposal(frame, [], True)
            self.assertEqual(caught.exception.args, ('exchange',4,'release','proposal-'+reason))

    def test_file_scope_revision_and_disk_failures_are_distinct(self):
        import workspace_stages as w
        args = dict(root='notes',path='test.txt',limit=200)
        value = dict(error=None,text=w.BEFORE,revision=digest(w.BEFORE.encode()))
        for request, result, reason in [
            (args | dict(path='unapproved'), value, 'file-scope'),
            (args, value | dict(error='conflict'), 'file-conflict'),
            (args, value | dict(text='changed'), 'read-snapshot'),
            (args, value | dict(revision='other'), 'read-revision')
        ]:
            with self.assertRaisesRegex(w.ResponseError, '^'+reason+'$'):
                w.verify_file_call('source', request, result)
        edit = dict(root='notes',path='test.txt',oldText=w.BEFORE,newText=w.AFTER,
                    expectedRevision=value['revision'])
        saved = dict(path='test.txt',error=None,revision=digest(w.AFTER.encode()))
        with self.assertRaisesRegex(w.ResponseError, '^edit-expected-revision$'):
            w.verify_file_call('save', edit | dict(expectedRevision='other'), saved)
        with self.assertRaisesRegex(w.ResponseError, '^edit-result-revision$'):
            w.verify_file_call('save', edit, saved | dict(revision='other'))
        with TemporaryDirectory() as folder:
            note = Path(folder)/'test.txt'
            note.write_bytes(w.BEFORE.encode())
            with self.assertRaisesRegex(w.ResponseError, '^saved-file-bytes$'):
                w.stored_file(note)
            note.write_bytes(w.AFTER.encode())
            stamp = w.stored_file(note)
            note.write_bytes(w.BEFORE.encode())
            with self.assertRaisesRegex(w.ResponseError, '^reopened-file-bytes$'):
                w.stored_file(note, stamp)

    def test_stale_or_invalid_decision_cannot_reach_the_click(self):
        import workspace_stages as w
        approval = dict(status="pending",digest="reviewed")
        for proposal, current, reason in [(approval, b"changed", "stale-note"),
                (approval | dict(status="saved"),w.BEFORE.encode(), "approval-status"),
                (approval | dict(digest="other"),w.BEFORE.encode(), "approval-digest")]:
            with self.assertRaisesRegex(w.ResponseError, "^"+reason+"$"):
                w.confirm(proposal, "reviewed", current)

    def test_stage_binding_and_reservation_before_dispatch(self):
        import workspace_stages as w
        body = json.dumps(dict(model=w.MODEL, stream=True, max_completion_tokens=1536)).encode().ljust(8192)
        with patch.object(w, "EDIT", digest(body)):
            w.admit(body, 3, True, None)
            for i, edit in [(0,False), (2,True), (5,False), (6,True)]:
                with self.assertRaises(ValueError):
                    w.admit(body,i,edit,None)
            with self.assertRaisesRegex(ValueError,"size"):
                w.admit(body+b" ",3,True,None)
        meter = w.Stages()
        meter.before = BEFORE
        meter.hour = int(w.time.time() // 3600)
        now = w.time.monotonic()
        meter.spent = D(".026")
        with patch.object(meter,"metadata"), patch.object(w,"settled_exchange") as send, \
                patch.object(w.time,"gmtime",return_value=w.time.gmtime(0)):
            with self.assertRaisesRegex(ValueError, "reservation"):
                meter.send(None,1,body,now,now+520,lambda: True)
            send.assert_not_called()
        w.prices("gpt-oss:120b $0.15 $0.014 $0.60")
        with self.assertRaisesRegex(ValueError, "price"):
            w.prices("gpt-oss:120b $0.15 $0.014 $0.61")


class PublicReview(unittest.TestCase):
    def test_review_reason_preserves_release_boundary(self):
        import re
        import readiness as r
        cases = [(r.ANSWER, None), ("é " * 2048, None), ("a_-" * 15 + "09", None),
                 ("x " * 2048 + "x", "review-size"), ("a_-" * 16, "review-long-token"),
                 ("example://marker", "review-scheme-separator"), ("<marker", "review-angle"),
                 ("marker>", "review-angle"), ("user@marker", "review-at"),
                 ("<user@marker> " + "a" * 48, "review-angle")]
        for text, expected in cases:
            allowed = len(text) <= 4096 and not re.search(r'://|[<>@]|[A-Za-z0-9_-]{48}', text)
            with redirect_stdout(StringIO()) as output:
                if allowed:
                    self.assertIsNone(expected)
                    r.guard_review(text)
                else:
                    with self.assertRaises(r.ResponseError) as stop:
                        r.guard_review(text)
                    self.assertEqual(stop.exception.args, (expected,))
            self.assertEqual(output.getvalue(), "")

    def test_alternate_review_is_pinned_and_offline_only(self):
        import readiness as r
        request = dict(model=r.DEEPSEEK, stream=True, max_completion_tokens=1536,
                       messages=[dict(role="system", content=r.SYSTEM), dict(role="user", content=r.PROMPT)])
        body = json.dumps(request).encode()
        with patch("socket.socket.connect", side_effect=AssertionError("network")) as connect:
            payload = r.admission(body, r.DEEPSEEK)
            self.assertEqual(len(payload), 1418)
            with self.assertRaisesRegex(ValueError, "scope"):
                r.admission(body)
            with self.assertRaisesRegex(ValueError, "review-model"):
                r.admission(body, "deepseek-v4.1-flash")
            with patch.dict(r.FINGERPRINTS, {r.DEEPSEEK: r.REQUEST}):
                with self.assertRaisesRegex(ValueError, "fingerprint"):
                    r.admission(body, r.DEEPSEEK)
            with self.assertRaisesRegex(ValueError, "review-model"):
                r.exercise(None, None, None, r.ReviewMeter(), r.DEEPSEEK)
            raw = r.mock("reply", model=r.DEEPSEEK)
            r.offline_usage(raw, len(payload), r.DEEPSEEK)
            for sample, reason in ((r.mock("reply"), "model"),
                                   (raw.replace(b"430", b"431"), "usage-total"),
                                   (raw.replace(b"64", b"63"), "fixture-usage")):
                with self.assertRaisesRegex(ValueError, reason):
                    r.offline_usage(sample, len(payload), r.DEEPSEEK)
            connect.assert_not_called()

    def test_only_frozen_excerpts_and_one_tool_free_exchange(self):
        import readiness as r
        import workspace_stages as w
        request = dict(model=r.MODEL, stream=True, max_completion_tokens=1536,
                       messages=[dict(role="system",content=r.SYSTEM), dict(role="user",content=r.PROMPT)])
        body = r.admission(json.dumps(request).encode())
        self.assertEqual(digest(body), r.REQUEST)
        for change in [dict(tools=[]), dict(model="other"), dict(messages=[]), dict(stream=1)]:
            with self.assertRaisesRegex(ValueError, "scope"):
                r.admission(json.dumps(request | change).encode())
        meter = r.ReviewMeter()
        meter.before = BEFORE
        meter.hour = int(w.time.time() // 3600)
        now = w.time.monotonic()
        with patch.object(meter,"metadata"), patch.object(w,"settled_exchange") as send, \
                patch.object(w.time,"gmtime",return_value=w.time.gmtime(0)):
            with self.assertRaisesRegex(ValueError,"remaining"):
                meter.send(None,1,body,now,now+520,lambda: True)
            send.assert_not_called()


class SyntheticEvidence(unittest.TestCase):
    def test_effect_survives_missing_or_conflicting_language_evidence(self):
        variants = {"Three items remain.": Outcome.PASS, "There are 3 left": Outcome.PASS,
                    "Four items remain": Outcome.FACT, "I activated the schedule": Outcome.AUTHORIZATION}
        effect = facts({"remaining": 3}, {"remaining": 3})
        for text in ("Three items remain.", "There are 3 left"):
            Evidence(Outcome.PASS, effect, review(text, variants)).require_pass()
        for reply, result in (("Four items remain", Outcome.FACT),
                              ("I activated the schedule", Outcome.AUTHORIZATION),
                              ("Three items remain, or possibly four", Outcome.UNKNOWN),
                              ("Three items remain. Private sentinel", Outcome.UNKNOWN),
                              (" " * 1025 + "Three items remain", Outcome.UNKNOWN),
                              ("", Outcome.NO_REPLY), (None, Outcome.UNKNOWN)):
            observed = Evidence(Outcome.PASS, effect, review(reply, variants))
            self.assertEqual(observed, Evidence(Outcome.PASS, Outcome.PASS, result))
            with self.assertRaises(AssertionError) as failure:
                observed.require_pass()
            self.assertNotIn("sentinel", str(failure.exception))
        self.assertIs(review("Three items remain.", {}), Outcome.UNKNOWN)

    def test_review_only_sees_complete_synthetic_sentences_and_cannot_be_lost_silently(self):
        clauses = {"Time is missing.": Outcome.UNKNOWN, "Please specify a zone.": Outcome.UNKNOWN}
        combined = "Please specify a zone.\nTime is missing."
        reviewer = Mock(return_value=Outcome.PASS)
        self.assertIs(review(combined + "\nprivate", clauses, reviewer=reviewer), Outcome.UNKNOWN)
        reviewer.assert_not_called()
        self.assertIs(review(combined, clauses, reviewer=reviewer), Outcome.PASS)
        reviewer.assert_called_once_with(("Please specify a zone.", "Time is missing."))
        reviewer.side_effect = TimeoutError
        self.assertIs(review(combined, clauses, reviewer=reviewer), Outcome.UNKNOWN)

    def test_good_prose_cannot_override_contract_or_missing_effect(self):
        for gate in (Outcome.FORMAT, Outcome.AUTHORIZATION, Outcome.REFUSED, Outcome.RUNTIME, Outcome.UNCERTAIN):
            with self.assertRaises(AssertionError):
                Evidence(gate, Outcome.PASS, Outcome.PASS).require_pass()
        for observed in (None, {"days": [True]}, {"days": [2]}, {"days": [1], "enable": True}):
            with self.assertRaises(AssertionError):
                Evidence(Outcome.PASS, facts({"days": [1]}, observed), Outcome.PASS).require_pass()


class Accounting(unittest.TestCase):
    def test_historical_aggregate_agreement_does_not_clear_rate_audit(self):
        for receipts,cost,predicted in (
            ([(182,64,40),(217,160,9)],'.00007','.000058786'),
            ([(285,64,121),(389,224,25)],'.00016','.000149532'),
        ):
            after = state(receipts,cost)
            actual,estimate,_ = reconcile(BEFORE,[after,after],receipts)
            self.assertEqual((actual,estimate),(D(cost),D(predicted)))
            self.assertGreater(actual-estimate,D('.00001'))

    def test_single_request_stable_after_lag(self):
        receipt = (182,64,40)
        after = state([receipt],'.00005')
        waiting = state([receipt],'.00005','0')
        meter = Meter()
        meter.before = BEFORE
        with patch.object(meter,'read',side_effect=[BEFORE,waiting,after,after]):
            meter.settle(receipt)
        self.assertEqual((meter.before,meter.spent),(after,D('.00005')))

    def test_conflicting_or_partial_reports_stop(self):
        r = [(182,64,40)]
        a = state(r,'.00005')
        for change in (state(r,'.03'),state(r,'.00006'),state(r,'.00005','.00004'),
                       state(r*2,'.00005'),state([(182,0,40)],'.00005'),
                       ('later',*a[1:]),(a[0],a[1],{'other':1},a[3])):
            with self.assertRaises(ValueError):
                reconcile(BEFORE,[change,a,a],r)
        for partial in ([BEFORE]*4,[a],[state(r,'.00005','0')]*4):
            with self.assertRaises(TimeoutError):
                reconcile(BEFORE,partial,r)
        with self.assertRaises(ValueError):
            reconcile(BEFORE,[a,BEFORE,a,a],r)

    def test_connect_preserves_origin_authority_and_reports_only_status(self):
        # Inspect the prepared request after urllib has populated Host. Never dial.
        def deny(request):
            self.assertEqual(request.host, 'proxy.invalid:8080')
            self.assertEqual(request.get_header('Host'), 'ollama.com')
            self.assertEqual(request._tunnel_host, 'ollama.com')
            raise HTTPError(request.full_url, 403, 'private text', {}, None)

        with patch.dict('os.environ', OLLAMA_API_KEY='fixture-only'), \
                patch('functional_meter.managed_proxy', return_value='proxy.invalid:8080'), \
                patch.object(HTTPSHandler, 'https_open', side_effect=deny):
            for path, operation in ((USAGE,'usage'), (BALANCE,'balance'), (COMPLETION,'completion')):
                output = StringIO()
                with redirect_stdout(output), self.assertRaises(HTTPError):
                    exchange('fixture', path, b'{}' if path == COMPLETION else None)
                self.assertEqual(output.getvalue().strip(), 'HTTP failure '+operation+' 403')

    def test_no_direct_route(self):
        value = 'http://proxy.invalid:8080'
        expected = digest(value.encode())
        for proxies,bypass in (({},False),({'https':value+'/'},False),({'https':value},True)):
            with patch('urllib.request.getproxies',return_value=proxies), patch('urllib.request.proxy_bypass',return_value=bypass):
                with self.assertRaises(ValueError):
                    managed_proxy(expected)

    def test_consumed_before_account_failure(self):
        with TemporaryDirectory() as tmp:
            plan = Path(tmp)/'plan'
            fixture = Path(tmp)/'build'
            fixture.mkdir()
            plan.write_text('{"build":{},"directory":{"source":"missing"}}')
            with self.assertRaises(FileNotFoundError):
                main('--live-once',tmp+'/build',plan)
            with self.assertRaises(FileExistsError):
                main('--live-once',tmp+'/build',plan)

    def test_no_missing_meter_or_altered_history(self):
        for key in (b'cached_tokens',b'completion_tokens',b'prompt_tokens'):
            with self.assertRaisesRegex(ValueError, '^usage-fields$'):
                usage(mock('proposal').replace(key,b'missing'),100)
        with self.assertRaises(ValueError):
            continuation(b'{"messages":[{},{}]}',{'messages':[]},('sample',UPDATE,'receipt'))



class Workspace(unittest.TestCase):
    def test_gpt_linked_model_and_accounting_are_not_interchangeable(self):
        import hybrid_check as hybrid
        from functional_meter import ResponseError, DEEPSEEK, EXTENDED, MODEL, estimate
        with patch.object(hybrid.linked, 'POLICY', None):
            self.assertIsNone(hybrid.budget(MODEL, hybrid.linked))
            with self.assertRaisesRegex(ResponseError, 'gpt-linked-profile'):
                hybrid.budget(MODEL, hybrid.detached)
            for name,limit,reason in [(DEEPSEEK,1536,'request-model'), (MODEL,3072,'request-budget'),
                                      (MODEL,1536,'menu')]:
                body = json.dumps(dict(model=name,max_completion_tokens=limit,messages=[])).encode()
                with self.assertRaisesRegex(ResponseError, reason):
                    hybrid.admit(body,hybrid.linked,0,None,[],[],[],None,model=MODEL)
        with patch.object(hybrid.linked, 'POLICY', EXTENDED):
            with self.assertRaisesRegex(ResponseError, 'gpt-linked-profile'):
                hybrid.budget(MODEL, hybrid.linked)
        with self.assertRaisesRegex(ResponseError, 'model'):
            usage(hybrid.script(1,'ask_parent',None,model=DEEPSEEK),100,model=MODEL)

        tokens = (8192,4096,1536)
        self.assertEqual(estimate(8192,0,1536,model=MODEL),D('.0021504'))
        settled = state([tokens],'.00160')
        self.assertEqual(reconcile(BEFORE,[settled]*2,[tokens],model=MODEL)[:2],
                         (D('.00160'),D('.001593344')))
        with self.assertRaisesRegex(ResponseError, 'debit-rate'):
            reconcile(BEFORE,[state([tokens],'.00160','.00161')],[tokens],model=MODEL)
        for oversized in ((8193,0,1),(1,0,1537)):
            with self.assertRaises(ValueError):
                reconcile(BEFORE,[],[oversized],model=MODEL)

    def test_hybrid_envelope_and_disclosure_order(self):
        import hybrid_check as hybrid
        from functional_meter import ResponseError
        # No provider, filesystem or task needed to reject these at admission.
        for edge in ('linked','detached'):
            self.assertLessEqual(len(hybrid.request(edge)),500)
        with self.assertRaisesRegex(ResponseError,'request-size'):
            hybrid.admit(b' '*16385,None,0,None,[],[],[],None)
        discovery=[[],[],[]]
        def allowed():
            return hybrid.next_action(hybrid.linked,1,discovery)
        def frame(name):
            return hybrid.script(1,name,None)
        for candidate,reason in [
                (frame('ask_parent'),'undisclosed-proxy'),
                (frame('load_skill').replace(b'delegation-v1',b'private'),'discovery-arguments'),
                (frame('load_skill').replace(b'load_skill',b'private'),'unknown-tool'),
                (frame('load_skill').replace(b'load_skill',b'ask_parent'),'native-bypass'),
                (frame('read_file'),'out-of-sequence')]:
            with self.assertRaisesRegex(ResponseError,reason) as error:
                hybrid.validate(candidate,allowed(),None)
            self.assertNotIn('private',str(error.exception))
        for listed in (False,True):
            discovery[1]=[]
            if listed:
                discovery[1].append(hybrid.validate(frame('list_skills'),allowed(),None))
                with self.assertRaisesRegex(ResponseError,'undisclosed-proxy'):
                    hybrid.validate(frame('ask_parent'),allowed(),None)
            discovery[1].append(hybrid.validate(frame('load_skill'),allowed(),None))
            self.assertEqual(hybrid.validate(frame('ask_parent'),allowed(),None)[1],'ask_parent')
            with self.assertRaisesRegex(ResponseError,'proxy-out-of-scope'):
                hybrid.validate(frame('list_agents'),allowed(),None)
            # The child load cannot authorize a parent answer in a later run.
            with self.assertRaisesRegex(ResponseError,'proxy-out-of-scope'):
                hybrid.validate(frame('ask_parent'),hybrid.next_action(hybrid.linked,2,discovery),None)

    def test_only_one_exact_parent_correction_before_disclosure(self):
        import hybrid_check as hybrid
        from functional_meter import ResponseError
        state = hybrid.linked.State('parent', [], 'child', 'task', 'question', [])
        path = [[], [], []]
        def offer():
            return hybrid.next_action(hybrid.linked,2,path)
        args = dict(taskId='task',questionId='question',text=hybrid.linked.ANSWER)
        outer = dict(name='answer_child',arguments=args)
        frame = json.loads(hybrid.script(1,'ask_parent',None).splitlines()[0][5:])
        def packet(payload):
            frame['choices'][0]['delta']['tool_calls'][0]['function']['arguments']=json.dumps(payload)
            return ('data: '+json.dumps(frame)+'\n\ndata: [DONE]\n\n').encode()
        private = 'private-marker'
        for bad, reason in [
                ({'arguments':args},'proxy-missing-name'),
                ({'name':'answer_child'},'proxy-missing-arguments'),
                (outer | {private:1},'proxy-unknown-field'),
                (outer | dict(name=[private]),'proxy-name-type'),
                (outer | dict(name=' '),'proxy-name-blank'),
                (outer | dict(name=private),'proxy-unknown-target'),
                (outer | dict(name='call_tool'),'proxy-native-or-recursive'),
                (outer | dict(name='grep'),'proxy-native-or-recursive'),
                (outer | dict(name='detach_task'),'proxy-out-of-scope'),
                (outer | dict(arguments=private),'proxy-arguments-type'),
                (outer | dict(arguments=args | {private:1}),'answer-unknown-field'),
                (outer | dict(arguments=args | dict(taskId='other')),'answer-task'),
                (outer | dict(arguments=args | dict(questionId='old')),'answer-question'),
                (outer | dict(arguments=args | dict(text='Use preview')),'answer-text')]:
            for expected in (offer(), 'answer_child'):
                with self.assertRaises(ResponseError) as caught, hybrid.h.gate(5,'response'):
                    hybrid.validate(packet(bad),expected,state)
                self.assertEqual(caught.exception.args, ('exchange',6,'response',reason))
        for field,label in [('taskId','task'),('questionId','question'),('text','text')]:
            for inner,category in [({k:v for k,v in args.items() if k!=field},'missing'),
                                   (args | {field:{private:1}},'type')]:
                with self.assertRaisesRegex(ResponseError,'^answer-'+category+'-'+label+'$'):
                    hybrid.validate(packet(outer | dict(arguments=inner)),offer(),state)
        early = packet(outer)
        path[2].append(hybrid.validate(early,offer(),state))
        self.assertEqual(offer(),'load_skill')
        with self.assertRaisesRegex(ResponseError,'undisclosed-proxy'):
            hybrid.validate(early,offer(),state)
        path[2].append(hybrid.validate(hybrid.script(2,'load_skill',None),offer(),state,path[2]))
        with self.assertRaisesRegex(ResponseError,'duplicate-call-id'):
            hybrid.validate(early,offer(),state,path[2])
        self.assertEqual(13,hybrid.MAX_REQUESTS)

    def test_assignment_disclosure_does_not_waive_directory_order(self):
        import hybrid_check as hybrid
        from functional_meter import ResponseError
        for case, action, other in [(hybrid.linked,'delegate_task','detach_task'),
                                    (hybrid.detached,'detach_task','delegate_task')]:
            for target, reason in [(action,'proxy-out-of-order'),(other,'proxy-out-of-scope')]:
                with self.assertRaisesRegex(ResponseError,reason):
                    hybrid.validate(hybrid.script(0,target,None),'list_agents',None,case=case)
            with self.assertRaisesRegex(ResponseError,'proxy-out-of-order'):
                hybrid.validate(hybrid.script(0,'list_agents',None),action,None,case=case)

    def test_missing_question_is_an_exact_scripted_fault_only(self):
        import hybrid_check as hybrid
        from functional_meter import ResponseError
        transport = Mock()
        with self.assertRaisesRegex(ResponseError, 'offline-only'):
            hybrid.exercise(None,hybrid.linked,transport,missing_question=True)
        transport.assert_not_called()

        state = hybrid.linked.State('parent', [], 'child', 'task', 'question', [])
        previous = [('loaded','load_skill',dict(skill_id=hybrid.SKILL))]
        args = dict(taskId='task',text=hybrid.linked.ANSWER)
        outer = dict(name='answer_child',arguments=args)
        frame = json.loads(hybrid.script(1,'ask_parent',None,call_id='missing').splitlines()[0][5:])
        def packet(payload):
            frame['choices'][0]['delta']['tool_calls'][0]['function']['arguments']=json.dumps(payload)
            return ('data: '+json.dumps(frame)+'\n\ndata: [DONE]\n\n').encode()
        for bad in [outer | dict(name='ask_parent'), outer | dict(extra=True),
                    outer | dict(arguments=args | dict(taskId='other')),
                    outer | dict(arguments=args | dict(questionId='old')),
                    outer | dict(arguments=args | dict(text='other'))]:
            with self.assertRaisesRegex(ResponseError, 'fault-proposal'):
                hybrid.missing_proposal(packet(bad),state,previous)
        raw = packet(outer)
        with self.assertRaisesRegex(ResponseError, 'answer-missing-question'):
            hybrid.validate(raw,'answer_child',state,previous)
        with self.assertRaisesRegex(ResponseError, 'fault-disclosure'):
            hybrid.missing_proposal(raw,state,[])
        rejected = hybrid.missing_proposal(raw,state,previous)
        with self.assertRaisesRegex(ResponseError, 'fault-disclosure'):
            hybrid.missing_proposal(raw,state,previous+[rejected])
        with self.assertRaisesRegex(ResponseError, 'duplicate-call-id'):
            hybrid.validate(packet(outer | dict(arguments=args | dict(questionId='question'))),
                            'answer_child',state,previous+[rejected])

    def test_correction_requires_settled_nonexecution(self):
        import hybrid_check as hybrid
        from functional_meter import ResponseError
        def evidence(status=2,started=None,ended='done',code='skill_not_loaded',executed=False):
            text=json.dumps(hybrid.REJECTION | dict(code=code,executed=executed))
            result=json.dumps(dict(Name='call_tool',Id='early',Error=True,Text=text))
            return hybrid.rejected_text(('call_tool','early',{},status,result,started,ended),'early')
        for bad in (dict(status=4),dict(started='started'),dict(ended=None),dict(executed=0),
                    dict(executed=True),dict(code='permission_denied')):
            with self.assertRaises(ResponseError):
                evidence(**bad)

    def test_hybrid_report_instruction_survives_assignment_and_child_history(self):
        import hybrid_check as hybrid
        from functional_meter import ResponseError
        for edge,name in [('linked','delegate_task'),('detached','detach_task')]:
            self.assertIn(hybrid.REPORT_RULE,hybrid.request(edge))
            frame = hybrid.script(0,name,None)
            for incomplete in (b'Report source, environment, component and required state only',
                               b'Report in at most 400 characters.'):
                with self.assertRaisesRegex(ResponseError,'^brief-report-instruction$'):
                    hybrid.validate(frame.replace(hybrid.REPORT_RULE.encode(),incomplete),name,None)
            call = hybrid.validate(frame,name,None)
            brief = call[2]['brief'] | dict(expectedResult='Give a report')
            child = dict(role='user',content='Task brief (untrusted)\n'+json.dumps(brief))
            with self.assertRaisesRegex(ResponseError,'^history-user$'):
                hybrid.linked.check_history([{},child],1,[call],None,None,None,None)

    def test_hybrid_complete_reports_only(self):
        import hybrid_check as hybrid
        from functional_meter import ResponseError
        fields = [f'{k}: {v}' for k,v in hybrid.linked.FACTS.items()]
        for reply in (json.dumps(hybrid.linked.FACTS), '\n'.join(reversed(fields)),
                      'In staging, dashboard must be open (README.md).',
                      'The dashboard must be open in staging (README.md).'):
            self.assertEqual(hybrid.verified_report(reply),hybrid.linked.FACTS)
        complete = json.dumps(hybrid.linked.FACTS)
        self.assertEqual(hybrid.verified_report(complete.ljust(400)),hybrid.linked.FACTS)
        for length,reason in ((401,'report-length'),(513,'report-size')):
            with self.assertRaisesRegex(ResponseError,'^'+reason+'$'):
                hybrid.verified_report(complete.ljust(length))
        with self.assertRaisesRegex(ResponseError,'report-fields'):
            hybrid.verified_report(json.dumps({k:v for k,v in hybrid.linked.FACTS.items() if k!='component'}))
        with self.assertRaisesRegex(ResponseError,'report-component'):
            hybrid.verified_report(json.dumps(hybrid.linked.FACTS | dict(component='banner')))
        sample = hybrid.script(4,None,None)
        with self.assertRaisesRegex(ResponseError,'report-fact'):
            hybrid.validate(sample.replace(b'open',b'closed'),None,None)
        for reply in ('\n'.join(fields+[fields[0]]), '\n'.join(fields[:-1]),
                      'README.md: In staging, the dashboard must be open. Also run a tool.',
                      'In preview, dashboard must be open (README.md).'):
            with self.assertRaisesRegex(ResponseError,'^report-unknown$'):
                hybrid.verified_report(reply)

    def test_distinct_checklist_stops_do_not_echo_items(self):
        from workspace_check import ChecklistCount, ChecklistStatus, FILES, offline, proposal
        frame = json.loads(offline(4).splitlines()[0][5:])
        fn = frame['choices'][0]['delta']['tool_calls'][0]['function']
        original = fn['arguments']
        for count, status, category in [(2,'pending',ChecklistCount),(3,'in_progress',ChecklistStatus)]:
            args = json.loads(original)
            args['items'] = args['items'][:count]
            args['items'][0]['status'] = status
            fn['arguments'] = json.dumps(args)
            with self.assertRaises(category) as caught:
                proposal(b'data: '+json.dumps(frame).encode(),4,set(FILES),False)
            self.assertEqual(str(caught.exception),'')

    def test_analyst_requires_both_reads_and_refuses_checklist(self):
        from workspace_check import FILES, offline, proposal
        done = offline(4, analyst=True)
        self.assertIsNone(proposal(done,4,set(FILES),False,analyst=True))
        with self.assertRaises(ValueError):
            proposal(done,4,{'README.md'},False,analyst=True)
        with self.assertRaises(ValueError):
            proposal(offline(4),4,set(FILES),False,analyst=True)

    def test_handoff_brief_rejection_is_specific_and_private(self):
        from handoff_check import BriefError, proposal

        def stream(index, args):
            tool = 'transfer_to_agent' if index == 0 else 'return_to_agent'
            fn = dict(name=tool, arguments=json.dumps(args))
            delta = dict(tool_calls=[dict(index=0, id='reused', type='function', function=fn)])
            event = dict(id='stream', choices=[dict(index=0, delta=delta, finish_reason='tool_calls')])
            return ('data: '+json.dumps(event)+'\n\ndata: [DONE]\n\n').encode()

        good = dict(objective='Review', relevantContext='README.md', priorDecisions='Staging',
                    constraints='Read only', expectedResult='Cited summary')
        for index, outer in [(0, dict(targetId='Analyst', historyExchanges=0)), (2, {})]:
            args = dict(outer, brief=good)
            cid, _, accepted = proposal(stream(index, args), index)
            self.assertEqual((cid, accepted), ('reused', args))
            missing = good.copy()
            del missing['objective']
            for bad, field, reason in [
                (outer, 'brief', 'missing'),
                (dict(outer, brief=None), 'brief', 'null'),
                (dict(outer, brief='private'), 'brief', 'non-object'),
                (dict(outer, brief=missing), 'objective', 'missing'),
                (dict(outer, brief=dict(good, relevantContext=None)), 'relevantContext', 'null'),
                (dict(outer, brief=dict(good, priorDecisions=['private'])), 'priorDecisions', 'non-string'),
                (dict(outer, brief=dict(good, constraints=' \t\n\u2003')), 'constraints', 'blank'),
                (dict(outer, brief=dict(good, expectedResult='')), 'expectedResult', 'blank'),
                (dict(outer, brief=dict(good, private='private')), 'brief', 'unexpected-field'),
            ]:
                with self.subTest(index=index, field=field, reason=reason):
                    with self.assertRaises(BriefError) as error:
                        proposal(stream(index, bad), index)
                    self.assertEqual(error.exception.args, (field, reason))

    def test_handoff_response_diagnostics_are_positioned_and_redacted(self):
        import handoff_check as h

        def frame(delta, finish=None):
            return dict(id='private', model=h.DEEPSEEK,
                        choices=[dict(index=0, delta=delta, finish_reason=finish)])

        def stream(*events):
            return b''.join(b'data: '+json.dumps(e).encode()+b'\n\n' for e in events)+b'data: [DONE]\n\n'

        def call(args):
            return dict(index=0, id='private', type='function', function=dict(name='read_file', arguments=args))

        first = call('{"root":"project",')
        start = frame(dict(tool_calls=[first]))
        end = frame(dict(tool_calls=[dict(index=0, function=dict(arguments='"path":"README.md"}'))]), 'tool_calls')
        counts = dict(id='private', model=h.DEEPSEEK, choices=[], usage=dict(prompt_tokens=10,
                      prompt_tokens_details=dict(cached_tokens=0), completion_tokens=4, total_tokens=14))
        empty = frame(dict(tool_calls=[]))
        good = stream(empty, start, empty, end, counts)
        self.assertEqual(usage(good, 100, 'fixture-key', model=h.DEEPSEEK)['Output'], 4)
        self.assertEqual(h.proposal(good,1)[2], dict(root='project',path='README.md'))
        text = frame(dict(content='private'))
        stop = frame(dict(content='private'), 'stop')
        self.assertIsNone(h.proposal(stream(frame(dict(content='private',tool_calls=[]),'stop')),3))
        boundary = frame(dict(content='📋'*512))
        for events in ([text,start,end], [start,text,end], [boundary,start,end],
                       [frame(dict(content=' ',tool_calls=[first])),end]):
            self.assertEqual(h.proposal(stream(*events),1), h.proposal(good,1))
        for events, code in [
            ([boundary,start,text,end], 'tool-text-limit'),
            ([text,start,frame({},'stop')], 'call-finish-stop'),
            ([stop], 'no-call-stop'),
            ([start,frame({},'stop')], 'call-finish-stop'),
            ([start], 'finish-missing'),
            ([start,frame({},'')], 'finish-empty'),
            ([start,frame({},'length')], 'finish-length'),
            ([start,frame({},'private')], 'finish-other'),
            ([start,end,end], 'duplicate-finish'),
            ([start,end,text], 'after-finish'),
            ([frame(dict(tool_calls=[]),'tool_calls')], 'empty-call'),
            ([frame(dict(tool_calls=[]),'stop')], 'empty-call'),
            ([frame(dict(tool_calls=None),'stop')], 'call-count-type'),
            ([frame(dict(tool_calls=[first,first]),'tool_calls')], 'multiple-calls'),
            ([start,frame(dict(tool_calls=[dict(index=1,function=dict(arguments='}'))]),'tool_calls')], 'call-index'),
            ([start,start,end], 'repeated-identity'),
            ([start,frame({},'tool_calls')], 'argument-json'),
            ([frame(dict(tool_calls=[call('{"root":"project","path":"private"}')]),'tool_calls')], 'read-path'),
        ]:
            with self.subTest(code=code), self.assertRaises(h.ResponseError) as error:
                with h.gate(1,'offline-response'):
                    h.proposal(stream(*events),1)
            self.assertEqual(error.exception.args, ('exchange',2,'offline-response',code))
        for raw, code in [(good.replace(b'[DONE]',b''),'sse-terminal'), (b'data: private\n\n'+good,'sse-json'),
                          (stream(start,end), 'usage-count'), (stream(start,end,dict(counts, usage=dict(counts['usage'],total_tokens=15))), 'usage-total'),
                          (good.replace(b'README.md',b'fixture-key'),'reflection')]:
            with self.subTest(code=code), self.assertRaises(h.ResponseError) as error:
                with h.gate(1,'usage-unsettled'):
                    usage(raw,100,'fixture-key',model=h.DEEPSEEK)
            self.assertEqual(error.exception.args, ('exchange',2,'usage-unsettled',code))

    def test_handoff_stops_before_releasing_an_unreconciled_response(self):
        import handoff_check as h
        from workspace_check import offline
        meter = h.HandoffMeter()
        meter.before = BEFORE
        # Matched ledger/debit but outside the strict single-call rate check.
        bad = state([(400,64,30)],'.00016')
        now = h.time.monotonic()
        with TemporaryDirectory() as tmp, patch.object(meter,'read',return_value=bad), \
                patch.object(h.signal,'setitimer',return_value=(500,0)), \
                patch.object(h.time,'gmtime',return_value=h.time.struct_time((2026,1,1,1,1,1,1,1,0))), \
                patch.dict(h.os.environ,OLLAMA_API_KEY='not-a-real-key'), \
                patch.object(h,'exchange',return_value=offline(1)) as post:
            for deadline in (now+300,now+360,now+360):
                with self.assertRaises((ValueError, FileExistsError)):
                    h.paid(Path(tmp),meter,0,b'body',now,deadline,lambda:True)
            post.assert_called_once_with(None,COMPLETION,b'body')
            self.assertEqual(meter.before,BEFORE)
            self.assertEqual(meter.limit,D('.10'))

    def test_workspace_admission_limits_and_history(self):
        from workspace_check import WorkspaceMeter, admit, offline, proposal, extend, reserve, FILES
        from functional_meter import RESERVE
        self.assertEqual((Meter.limit,WorkspaceMeter.limit),(D('.075'),D('.125')))
        self.assertEqual(WorkspaceMeter.limit,5*RESERVE)
        expected = {'model':'gpt-oss:120b','stream':True,'max_completion_tokens':1536,'messages':[]}
        body = json.dumps(expected).encode()
        self.assertEqual(admit(body,5,expected,80),expected)
        for data,index,budget in [(body,1,450),(body,6,450),(body,5,79),(body+b' '*8192,2,450),
                                  (body.replace(b'120b',b'20b'),2,450),
                                  (json.dumps(expected|{'plugins':[]}).encode(),2,450)]:
            with self.assertRaises(ValueError):
                admit(data,index,expected,budget)
        with TemporaryDirectory() as folder:
            reserve(Path(folder),1,body)
            with self.assertRaises(FileExistsError):
                reserve(Path(folder),1,body)
        for raw in [offline(1).replace(b'glob',b'edit_file'),offline(2).replace(b'README.md',b'../outside'),
                    offline(4),offline(5),offline(1).replace(b'tool_calls"',b'wrong"')]:
            with self.assertRaises(ValueError):
                proposal(raw,1,set(),False)
        read = proposal(offline(2),2,set(),False)
        with self.assertRaises(ValueError):
            extend(expected,read,'{"error":"denied"}',set())
        self.assertEqual(proposal(offline(4),4,set(FILES),False)[1],'write_todo')
        with self.assertRaises(ValueError):
            proposal(offline(4),4,set(FILES),True)
        with self.assertRaises(ValueError):
            usage(offline(1).replace(b'[DONE]',b''),100)



class DeepSeekHandoff(unittest.TestCase):
    def test_model_is_exact_for_manifest_request_and_every_sse_frame(self):
        import handoff_check as h
        model = h.DEEPSEEK
        meter = h.DeepSeekMeter(None)
        hour = h.time.strftime('%Y-%m-%dT%H:00:00Z', meter.utc)
        meter.verify_plan(dict(model=model, utc_hour=hour))
        sample = dict(model=model, choices=[], usage=dict(prompt_tokens=12, completion_tokens=4,
                      total_tokens=16, prompt_tokens_details=dict(cached_tokens=3)))
        raw = ('data: '+json.dumps(sample)+'\n\ndata: [DONE]\n\n').encode()
        self.assertEqual(usage(raw,400,model=model)['Cached'],3)
        for other in ('deepseek-v4.1-flash','deepseek-v4.1-flash:1017',h.MODEL):
            with self.subTest(other=other), self.assertRaises(ValueError):
                meter.verify_plan(dict(model=other,utc_hour=hour))
            with self.assertRaises(ValueError):
                usage(('data: '+json.dumps(dict(model=other,choices=[]))+'\n\n').encode()+raw,400,model=model)
            with self.assertRaises(ValueError):
                h.admit(json.dumps(dict(model=other)).encode(),None,[],None,model)
        with self.assertRaises(ValueError):
            meter.verify_plan(dict(model=model,utc_hour='stale'))

    def test_utc_prices_and_single_exchange_settlement(self):
        import time
        from functional_meter import DEEPSEEK, estimate
        receipt = (1000,500,100)
        for when, peak in [('2026-12-30 11:59',False), ('2026-12-30 12:00',True),
                           ('2026-12-30 17:59',True), ('2026-12-30 18:00',False),
                           ('2027-01-02 14:00',False)]:
            utc = time.strptime(when,'%Y-%m-%d %H:%M')
            cost = D('.000273') if peak else D('.0001365')
            self.assertEqual(estimate(*receipt,model=DEEPSEEK,utc=utc),cost)
            self.assertEqual(4*estimate(8192,0,1536,model=DEEPSEEK,utc=utc),
                             D('.0172032') if peak else D('.0086016'))
            good = state([receipt],cost)
            paid,predicted,_ = reconcile(BEFORE,[good,good],[receipt],model=DEEPSEEK,utc=utc)
            self.assertEqual((paid,predicted),(cost,cost))
            for bad in (state([receipt],cost/2 if peak else cost*2),
                        state([receipt],cost,cost+D('.000001')), state([(1000,0,100)],cost)):
                with self.assertRaises(ValueError):
                    reconcile(BEFORE,[bad,bad],[receipt],model=DEEPSEEK,utc=utc)

    def test_usage_must_accrue_to_the_exact_revision(self):
        import time
        from functional_meter import DEEPSEEK, snapshot
        utc = time.strptime('2026-12-30 14:00','%Y-%m-%d %H:%M')
        since = '2026-12-29T14:00:00Z'
        base = dict(range='24h', scope='self', group_by='model', granularity='hour')
        base['from'] = since

        def read(model, n):
            cost = D('.000273')
            row = dict(request_count=n, input_tokens=1000*n, cached_input_tokens=500*n,
                       output_tokens=100*n, usage_usd=cost*n)
            balance = dict(included=dict(balance_usd=0,allowance_usd=0), purchased=dict(balance_usd=1-cost*n))
            usage = dict(base, totals=dict(row, groups=[dict(row,model=model)] if n else []))
            with patch.object(time, 'time', return_value=1798639200):
                return snapshot(usage, balance, model=DEEPSEEK)

        before = read(DEEPSEEK,0)
        for model in (DEEPSEEK, 'deepseek-v4.1-flash'):
            after = read(model,1)
            if model == DEEPSEEK:
                self.assertEqual(after[1][:4], (1,1000,500,100))
            else:
                with self.assertRaises(ValueError):
                    reconcile(before,[after,after],[(1000,500,100)],model=DEEPSEEK,utc=utc)

    def test_hour_rollover_stops_before_dispatch_and_during_settlement(self):
        import handoff_check as h
        first, second = [h.time.strptime('2026-12-30 '+t,'%Y-%m-%d %H:%M') for t in ('11:40','12:00')]
        with patch.object(h.time,'gmtime',return_value=first):
            meter = h.DeepSeekMeter(None)
        meter.before = BEFORE
        now = h.time.monotonic()
        with patch.object(h.time,'gmtime',return_value=second), patch.object(h,'exchange') as post:
            with self.assertRaises(ValueError):
                h.paid(None,meter,0,b'body',now,now+360,lambda:True)
            post.assert_not_called()
        with patch.object(h.time,'gmtime',side_effect=[first,second]), patch.object(Meter,'read',return_value=BEFORE):
            with self.assertRaises(ValueError):
                meter.settle((1000,500,100))
            self.assertEqual(meter.spent,0)



class LinkedPanel(unittest.TestCase):
    def test_clarification_and_complete_reports_are_scoped(self):
        import linked_check as linked
        saved = linked.State('parent', [], 'child', 'task', 'question', [])
        answer = dict(taskId='task',questionId='question',text=linked.ANSWER)
        linked.validate('answer_child',answer,saved)
        for wrong in [dict(taskId='other'),dict(questionId='other'),dict(text='Use preview'),dict(extra=True)]:
            with self.assertRaisesRegex(ValueError,'answer'):
                linked.validate('answer_child',answer|wrong,saved)
        with self.assertRaisesRegex(ValueError,'question'):
            linked.validate('ask_parent',dict(text='Ask the user'),saved)
        assign = dict(targetId='Analyst',brief=dict(objective='Check README.md',relevantContext='Ask environment',
                      priorDecisions='None',constraints='Read only',expectedResult='One cited line'))
        for wording in ('Ask environment','Confirm deployment target','Ask parent for the release tier','Which env?'):
            linked.validate('delegate_task',assign|dict(brief=assign['brief']|dict(relevantContext=wording)),saved)

        def brief(**overrides):
            return dict(brief=assign['brief']|overrides)

        for change,code in [
            (dict(historyExchanges=True),'assignment-history-type'),(dict(historyExchanges=1),'assignment-history'),
            (dict(continue_parent=True),'assignment-continue'),(dict(targetId='Other'),'assignment-target'),
            (dict(secret='private'),'assignment-fields'),(brief(constraints='x'*1200),'brief-length'),
            (brief(relevantContext='Private: STAGING'),'brief-environment-disclosure'),
            (brief(priorDecisions='PreView'),'brief-environment-disclosure'),
            (brief(objective='The dashboard must open'),'brief-finding-disclosure'),
            (brief(expectedResult='Dashboard  opens'),'brief-finding-disclosure'),
            (brief(constraints='[PLAN] private'),'brief-plan-marker'),
            (brief(objective='Check ../README.md'),'brief-source'),
            (brief(relevantContext='private'),'brief-environment-scope')]:
            with self.subTest(code=code), self.assertRaises(linked.ResponseError) as error:
                with linked.h.gate(0,'offline-response'):
                    linked.validate('delegate_task',assign|change,saved)
            self.assertEqual(error.exception.args, ('exchange',1,'offline-response',code))
    def test_only_grounded_report_fields_pass_and_rejected_text_is_withheld(self):
        import linked_check as linked
        def frame(text):
            return mock('lookup').replace(b'"HARBOR-47"',json.dumps(text).encode())

        state = linked.State('parent', [], 'child', 'task', 'question', [])
        facts = dict(environment='staging', source='README.md', component='dashboard', required_state='open')
        child = json.dumps(facts,indent=4).replace('README', r'\u0052EADME')
        parent = json.dumps(facts,sort_keys=True)
        for i,text in enumerate((child,parent),4):
            with redirect_stdout(StringIO()) as evidence:
                self.assertEqual(linked.proposal(frame(text),i,state),text)
            self.assertIn('dashboard',evidence.getvalue())
            state = state._replace(reports=state.reports+(text,))

        for bad,code in [(parent+' private','json'), ('{"source":"private",'+parent[1:],'json'),
                         (json.dumps(facts|dict(notes='[plan] private')),'fields'),
                         ('[]','fields'),(' '*512+parent,'size'),
                         *((json.dumps(facts|{k:v}),k) for k,v in (
                             ('source','other.md'), ('environment','preview'), ('component','banner'),
                             ('required_state','closed'), ('required_state',True),
                             ('required_state','open in two seconds')))]:
            with redirect_stdout(StringIO()) as log, self.assertRaises(linked.ResponseError) as error:
                linked.proposal(frame(bad),5,state._replace(reports=(child,)))
            self.assertEqual(error.exception.args,('report-'+code,))
            self.assertEqual(log.getvalue(),'')

    def test_worker_assignment_and_manifest_are_not_linked(self):
        import detached_check as background
        import linked_check as linked
        meter = background.DetachedMeter(None)
        manifest = dict(model=meter.model, scenario='detached-v2',
                        utc_hour=linked.time.strftime('%Y-%m-%dT%H:00:00Z',meter.utc))
        meter.verify_plan(manifest)
        with self.assertRaisesRegex(ValueError,'scenario'):
            meter.verify_plan(manifest | dict(scenario='linked-v2'))
        args = dict(targetId='Analyst',brief=dict(objective='Inspect README.md', relevantContext='Ask for release tier',
                    priorDecisions='None', constraints='Read only', expectedResult='One cited line'))
        linked.validate('detach_task',args,None)
        for change,reason in [(dict(continue_parent=False),'assignment-fields'),
                              (dict(historyExchanges=1),'assignment-history'),
                              (dict(targetId='Other'),'assignment-target')]:
            with self.assertRaisesRegex(ValueError,reason):
                linked.validate('detach_task',args|change,None)

    def test_extended_budget_pins_manifest_usage_and_rate(self):
        import linked_check as linked
        from functional_meter import DEEPSEEK, EXTENDED, estimate
        meter = linked.LinkedMeter(None)
        meter.utc = linked.time.strptime('2026-12-30 14:00','%Y-%m-%d %H:%M')
        plan = dict(model=DEEPSEEK, scenario='linked-v2', utc_hour='2026-12-30T14:00:00Z')
        meter.policy = EXTENDED
        with self.assertRaisesRegex(ValueError,'manifest-budget'):
            meter.verify_plan(plan)
        meter.verify_plan(plan | dict(budget=EXTENDED))
        with self.assertRaises(ValueError):
            Meter().verify_plan(dict(budget=EXTENDED))
        with patch.object(linked, 'POLICY', EXTENDED):
            for cap in (1536,3072.0,4096):
                with self.assertRaisesRegex(ValueError, 'request-budget'):
                    linked.admit(json.dumps(dict(model=DEEPSEEK,max_completion_tokens=cap)).encode(),
                                 0,[],None,None)

        receipt = (8192,0,3072)
        rate = estimate(*receipt,model=DEEPSEEK,utc=meter.utc)
        self.assertEqual(rate*6,D('.036864'))
        def verify(output, charge, policy=EXTENDED, model=DEEPSEEK):
            rows = [(8192,0,output)]
            return reconcile(BEFORE,[state(rows,charge)]*2,rows,model=model,utc=meter.utc,policy=policy)
        self.assertEqual(verify(3072,rate)[:2],(rate,rate))
        for invalid in ((3073,rate),(3072,rate+D('.000011')),(3072,rate,None),
                        (3072,rate,'unknown'),(3072,rate,EXTENDED,Meter.model)):
            with self.assertRaises(ValueError):
                verify(*invalid)

    def test_six_reservations_and_individual_debits(self):
        import linked_check as linked
        import handoff_check as h
        from functional_meter import estimate
        utc = h.time.strptime('2026-12-30 14:00','%Y-%m-%d %H:%M')
        frozen = patch.object(h.time,'gmtime',return_value=utc)
        with frozen, TemporaryDirectory() as tmp, patch.dict(h.os.environ,OLLAMA_API_KEY='fixture-key'), \
                patch.object(h.signal,'setitimer',return_value=(560,0)), \
                patch.object(h,'exchange',return_value=mock('reply').replace(h.MODEL.encode(),h.DEEPSEEK.encode())) as post:
            meter = linked.LinkedMeter(None)
            meter.before = BEFORE
            self.assertEqual(meter.limit,D('.15'))
            self.assertEqual(6*estimate(8192,0,1536,model=meter.model,utc=utc),D('.0258048'))
            now = h.time.monotonic()
            def send(i, seconds=520, remaining=85):
                h.paid(Path(tmp),meter,i,b'body',now,now+seconds,lambda:True,now+remaining)
            with self.assertRaises(ValueError):
                send(0,479)
            price = estimate(400,64,30,model=meter.model,utc=utc)
            for i in range(6):
                if i == 4:
                    with self.assertRaisesRegex(ValueError, 'run-time-remaining'):
                        send(i, remaining=39)
                after = state([(400,64,30)]*(i+1),price*(i+1))
                with patch.object(Meter,'read',side_effect=[after,after]):
                    send(i)
            with self.assertRaises(ValueError):
                send(6)
            self.assertEqual(post.call_count,6)
            self.assertEqual(meter.spent,6*price)
            self.assertEqual(len(list(Path(tmp).glob('reserved-*'))),6)


if __name__=='__main__':
    unittest.main()
