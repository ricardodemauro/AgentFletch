"""No browser, secrets, or provider calls."""
import unittest
from unittest.mock import patch
from urllib.error import HTTPError
from urllib.request import HTTPSHandler
from contextlib import redirect_stdout
from io import StringIO
from functional_meter import D, Meter, reconcile, managed_proxy, digest, exchange, USAGE, BALANCE, COMPLETION
from reopen import mock, usage, continuation, main, UPDATE
from tempfile import TemporaryDirectory
from pathlib import Path

BEFORE = ('hour',(0,)*5,{},D(1))


def state(receipts, cost, debit=None):
    totals = (len(receipts), *map(sum,zip(*receipts)), D(cost))
    return ('hour',totals,{},D(1)-D(debit if debit is not None else cost))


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
            with self.assertRaises(KeyError):
                usage(mock('proposal').replace(key,b'missing'),100)
        with self.assertRaises(ValueError):
            continuation(b'{"messages":[{},{}]}',{'messages':[]},('sample',UPDATE,'receipt'))


if __name__=='__main__':
    unittest.main()
