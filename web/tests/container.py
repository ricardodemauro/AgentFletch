"""Run only on a disposable Docker engine. Never print the pairing code or export data."""
import json
from pathlib import Path
import ssl
import subprocess
import uuid

from published import Site


def smoke():
    root = Path(__file__).resolve().parents[2]
    project = 'af-test-' + uuid.uuid4().hex

    def compose(*args):
        return subprocess.check_output(['docker', 'compose', '-p', project, '-f', 'compose.yaml', *args],
                                       cwd=root, text=True)

    def read(path):
        return compose('exec', '-T', 'app', 'cat', path).strip()

    site = Site(root, root)
    site.port = 7246
    site.origin = 'https://localhost:7246'
    try:
        compose('up', '--build', '--wait', '--wait-timeout', '90')
        assert compose('port', 'app', '7246').strip() == '127.0.0.1:7246'
        assert int(compose('exec', '-T', 'app', 'id', '-u')) != 0
        site.tls = ssl.create_default_context(cadata=read('/identity/localhost.crt'))
        get = site.request
        for first in (True, False):
            if not first:
                compose('stop')
                compose('up', '--no-build', '--wait', '--wait-timeout', '90')
            get('/api/agents', 401)
            get('/', 403, host='foreign.invalid')
            assert b'<af-chat' in get('/')
            get('/api/session')
            code = {'code': read('/state/data/pairing.txt')}
            get('/api/session', 403, 'POST', code, origin=False)
            get('/api/session', 403, 'POST', code, xsrf=False)
            get('/api/session', 204, 'POST', code)
            model, = json.loads(get('/api/models'))
            assert json.loads(get('/api/system'))['container'] is True
            assert not model['configured'] and not model['workspace']['allowLocal']
            get('/api/provider', 400, 'POST', dict(action='inspect', revision=model['revision']))
            if first:
                thread = json.loads(get('/api/threads', 200, 'POST', {'agentId': 'Outline'}))['id']
            get('/ws/' + thread, 403, upgrade=True, origin=False)
            get('/ws/' + thread, 101, upgrade=True)
    finally:
        # Only the unique throwaway test project on the CI runner.
        compose('down', '--volumes')


if __name__ == '__main__':
    smoke()
