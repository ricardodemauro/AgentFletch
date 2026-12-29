"""Private preview gates. Only the offline provider fixture may dispatch."""
from contextlib import contextmanager
from datetime import datetime, timedelta, timezone
from pathlib import Path
from tempfile import TemporaryDirectory
from unittest.mock import patch
import json
import subprocess
import os
import secrets
import sys

from published import Site

HOST = 'preview.test'
ORIGIN = 'https://' + HOST
HEADER = 'X-AgentFletch-Admission'


class Preview(Site):
    def __init__(self, output, directory):
        super().__init__(output, directory)
        self.origin = ORIGIN
        self.proof = secrets.token_hex(32)

    def initialize(self):
        env = dict(os.environ, AGENTFLETCH_PREVIEW_ORIGIN=ORIGIN,
                   AGENTFLETCH_PREVIEW_PROOF=self.proof, AGENTFLETCH_PREVIEW_LIMIT='5')
        env.pop('OLLAMA_API_KEY', None)
        env.pop('OPENROUTER_API_KEY', None)
        subprocess.run(['dotnet', self.output / 'AgentFletch.Web.dll', self.data, '--init-preview'],
                       env=env, cwd=self.data, timeout=15, check=True)

    @contextmanager
    def run(self, fixture):
        with patch.dict(os.environ, AGENTFLETCH_PREVIEW_ORIGIN=ORIGIN,
                        AGENTFLETCH_PREVIEW_PROOF=self.proof, AGENTFLETCH_PREVIEW_LIMIT='5'):
            with self.running(fixture.resolve(), ready={"status": 403}):
                yield

    def get(self, path, status=200, **options):
        return self.request(path, status, host=HOST, extra={HEADER: self.proof}, **options)


def verify(site, fixture):
    # Check startup failures on the actual host with a synthetic key. No prompt.
    def reject(reason=b'Invalid private preview configuration', *, init=False, **changes):
        env = dict(os.environ, AGENTFLETCH_PREVIEW_ORIGIN=ORIGIN, AGENTFLETCH_PREVIEW_PROOF=site.proof,
                   AGENTFLETCH_PREVIEW_LIMIT='5', OLLAMA_API_KEY='fixture-ollama-secret')
        env.update(changes)
        result = subprocess.run(['dotnet', site.output / 'AgentFletch.Web.dll', site.data, '--init-preview' if init else str(site.port)],
                                cwd=site.data, env=env, stdout=subprocess.DEVNULL, stderr=subprocess.PIPE, timeout=12)
        assert result.returncode and reason in result.stderr
        assert site.proof.encode() not in result.stderr and b'fixture-ollama-secret' not in result.stderr

    reject(b'owner.lock')  # Empty replacement storage cannot mint a lease.
    assert not list(site.data.iterdir())
    if os.name == 'posix':
        site.data.chmod(0o750)
        reject(b'owner-only', init=True)
        site.data.chmod(0o700)
    site.initialize()
    reject(b'owner.lock', init=True)
    reject(AGENTFLETCH_PREVIEW_ORIGIN='https://*.test')
    reject(AGENTFLETCH_PREVIEW_ORIGIN='http://preview.test')
    reject(AGENTFLETCH_PREVIEW_PROOF='bad')
    reject(AGENTFLETCH_PREVIEW_LIMIT='21')
    with site.run(fixture):
        reject(b'owner.lock')  # A second process cannot acquire the directory.
        site.request('/', 403, host=HOST)
        site.request('/', 403, host=HOST, extra={HEADER: 'bad'})
        site.request('/', 403, host='other.test', extra={HEADER: site.proof})
        for field in ['Forwarded', 'x-Forwarded-Host', 'X-Forwarded-Proto']:
            site.request('/', 403, host=HOST, extra={HEADER: site.proof, field: 'malformed'})
        site.get('/api/threads', 401)
        site.get('/api/session')
        site.get('/api/session', 403, method='POST', body={'code': site.code()}, xsrf=False)
        site.get('/api/session', 204, method='POST', body={'code': site.code()})
        assert json.loads(site.get('/api/agents')) == ['Cloud checklist']
        model, = json.loads(site.get('/api/models'))
        assert model['id'] == 'v1/ollama/gpt-oss:120b' and model['configured']
        thread, = json.loads(site.get('/api/threads'))
        assert thread['model'] == model and thread['agentId'] == 'Cloud checklist'
        site.get('/api/threads', 405, method='POST', body={'agentId': 'Echo'})
        endpoint = '/ws/' + thread['id']
        site.get(endpoint, 401, upgrade=True, cookies=False)
        site.get(endpoint, 403, upgrade=True, origin=False)
        site.get(endpoint, 403, upgrade=True, origin=None)
        site.request(endpoint, 403, host=HOST, upgrade=True)
        site.request(endpoint, 403, host='other.test', upgrade=True, extra={HEADER: site.proof, 'X-Forwarded-Host': HOST})
        site.get(endpoint, 101, upgrade=True)
        site.get('/api/session', 204, method='DELETE')
        site.get(endpoint, 401, upgrade=True)
    reject(b'JsonException', AGENTFLETCH_PREVIEW_LIMIT='20')
    reject(b'Invalid or expired preview', AGENTFLETCH_PREVIEW_ORIGIN='https://other.test')
    lease = site.data / 'owner.lock'
    original = lease.read_bytes()
    lease.write_bytes(original[:-1])
    reject(b'JsonException')
    # Advance this isolated lease to the expiry boundary, preserving all slots.
    record = json.loads(original[:-5])
    end = datetime.now(timezone.utc).replace(microsecond=0) + timedelta(seconds=10)
    record['Ends'] = end.isoformat()
    lease.write_bytes(json.dumps(record, separators=(',', ':')).encode() + original[-5:])
    with site.run(fixture):
        site.get('/api/threads', 401)
        assert site.process.wait(timeout=20) == 0
        assert datetime.now(timezone.utc) >= end
    reject(b'Invalid or expired preview')
    assert not (site.data / 'dispatches').exists()


if __name__ == '__main__':
    with TemporaryDirectory() as data:
        verify(Preview(sys.argv[1], data), Path(sys.argv[2]))
    print('PASS preview proxy admission, session, WSS and restricted catalog')
