"""Read-only account checks for isolated GPT-OSS browser acceptance. Never infer billing precision."""
from decimal import Decimal as D
import json
import os
import time
import urllib.request as http
from urllib.error import HTTPError
from urllib.parse import urlsplit
from functional import MODEL, digest, require

RESERVE = D('.025')
LIMIT = 3 * RESERVE
USAGE = 'api/usage?range=24h&scope=self&group_by=model'
BALANCE = 'api/balance'
COMPLETION = 'v1/chat/completions'


def unique(pairs):
    obj = dict(pairs)
    require(len(obj) == len(pairs))
    return obj


def parse(raw):
    return json.loads(raw, parse_float=D, object_pairs_hook=unique)


class NoRedirect(http.HTTPRedirectHandler):
    def redirect_request(self, *args):
        return None


def managed_proxy(expected):
    proxy = http.getproxies().get('https')
    require(proxy and digest(proxy.encode()) == expected and not http.proxy_bypass('ollama.com'))
    url = urlsplit(proxy)
    require(url.scheme == 'http' and url.hostname and url.port and url.username is None)
    require(url.path in ('','/') and not url.query and not url.fragment)
    return url.netloc


def exchange(proxy, path, body=None):
    require(path in (USAGE, BALANCE) if body is None else path == COMPLETION)
    key = os.environ['OLLAMA_API_KEY']
    require(0 < len(key) <= 4096 and all('!' <= c <= '~' for c in key))
    mime = 'application/json' if body is None else 'text/event-stream'
    # set_proxy runs before urllib's default Host selection in this explicit
    # CONNECT path. Pin the inner HTTP authority to the TLS destination.
    headers = {'Authorization':'Bearer '+key, 'Accept':mime, 'Host':'ollama.com'}
    if body is not None:
        headers['Content-Type'] = 'application/json'
    request = http.Request('https://ollama.com/'+path, body, headers)
    request.set_proxy(managed_proxy(proxy), 'http')
    try:
        response = http.build_opener(http.ProxyHandler({}), NoRedirect).open(request, timeout=12)
    except HTTPError as exc:
        operation = {USAGE:'usage', BALANCE:'balance', COMPLETION:'completion'}[path]
        print('HTTP failure', operation, exc.code, flush=True)
        exc.close()
        raise
    with response:
        require(response.status == 200 and response.headers.get_content_type() == mime)
        limit = 1048576 if body is not None else 102400
        raw = response.read(limit+1)
        require(0 < len(raw) <= limit and key.encode() not in raw)
        return raw if body is not None else parse(raw)


def counts(row):
    values = tuple(row[k] for k in ('request_count','input_tokens','cached_input_tokens','output_tokens','usage_usd'))
    require(all(type(v) is int and v >= 0 for v in values[:4]) and values[2] <= values[1])
    require(type(values[4]) in (int,D) and values[4] >= 0)
    return values


def snapshot(usage, balance):
    require((usage['range'],usage['scope'],usage['group_by'],usage['granularity']) == ('24h','self','model','hour'))
    total = usage['totals']
    require('remainder' not in total and usage['from'] == time.strftime('%Y-%m-%dT%H:00:00Z',time.gmtime(time.time()-86400)))
    groups = {r['model']:counts(r) for r in total['groups']}
    require(len(groups) == len(total['groups']) and all(type(k) is str and k for k in groups))
    require(counts(total) == tuple(sum(v[i] for v in groups.values()) for i in range(5)))
    included = balance['included']
    require(included['balance_usd'] == included['allowance_usd'] == 0)
    purchased = balance['purchased']['balance_usd']
    require(type(purchased) in (D,int) and purchased >= 0)
    return usage['from'],groups.pop(MODEL,(0,)*5),groups,purchased


def estimate(i,c,o):
    return ((i-c)*D('.15') + c*D('.014') + o*D('.60'))/1000000


def reconcile(before, samples, receipts):
    # A batch is used only for replaying historical aggregate observations offline.
    require(receipts and all(type(v) is int for r in receipts for v in r))
    require(all(0 <= c <= i <= 8192 and i and 0 < o <= 1536 for i,c,o in receipts))
    expected = (len(receipts), *map(sum,zip(*receipts)))
    predicted = sum(estimate(*r) for r in receipts)
    seen = paid = settled = None
    for after in samples:
        require(before[0] == after[0] and before[2] == after[2])
        delta = tuple(a-b for a,b in zip(after[1],before[1],strict=True))
        debit = before[3]-after[3]
        require(seen is None or seen == delta)
        require(paid is None or paid == debit)
        if any(delta):
            require(delta[:4] == expected and 0 < delta[4] <= RESERVE*len(receipts))
            seen = delta
        if debit:
            require(0 < debit <= RESERVE*len(receipts))
            paid = debit
        if seen and paid:
            print('observed requests/input/cached/output/usage',*seen,'debit',paid,flush=True)
        if len(receipts) == 1:
            for value in (seen[4] if seen else None, paid):
                if value is not None:
                    require(abs(value-predicted) <= D('.00001'))
        if seen and paid:
            require(seen[4] == paid)
            if settled == after:
                return paid,predicted,after
            settled = after
    raise TimeoutError()


class Meter:
    limit = LIMIT
    def __init__(self, proxy=None):
        self.proxy = proxy
        self.next_read = 0
        self.before = None
        self.spent = D(0)

    def get(self,path):
        time.sleep(max(0,self.next_read-time.monotonic()))
        value = exchange(self.proxy, path)
        self.next_read = time.monotonic()+6.2
        return value

    def read(self):
        return snapshot(self.get(USAGE),self.get(BALANCE))

    def ready(self):
        require(time.gmtime().tm_min < 50)
        first = self.read()
        require(first == self.read() and first[3] >= self.limit)
        require(self.before is None or first == self.before)
        self.before = first

    def settle(self, receipt):
        def samples():
            end = time.monotonic()+60
            for _ in range(4):
                state = self.read()
                require(time.monotonic() <= end)
                yield state
        debit,predicted,after = reconcile(self.before,samples(),[receipt])
        self.spent += debit
        print('tokens input/cached/output',*receipt,'usage=debit',debit,'estimate',predicted,flush=True)
        # Retain the existing single-request anomaly stop. No aggregate rate audit verdict.
        require(self.spent <= self.limit)
        self.before = after
