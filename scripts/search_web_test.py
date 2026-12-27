"""Exercise a disposable packaged consumer with a sleeping child. No DDGS import."""
import os
from pathlib import Path
import signal
import subprocess
import sys
import time


def verify_process(output):
    # The package harness supplies a fresh directory without a real search script.
    script = output / "search.py"
    with script.open("x") as fixture:
        fixture.write('''import os, sys, time
assert sys.flags.isolated
assert set(os.environ) <= {"SEARCH_PROXY", "SEARCH_CA", "LC_CTYPE"}
assert os.environ["SEARCH_PROXY"] == "http://route.invalid:8080"
assert os.environ["SEARCH_CA"] == os.path.abspath("search.py")
assert "canary" not in sys.stdin.read()
with open("ready", "w") as ready:
    ready.write(str(os.getpid()))
time.sleep(30)
''')
    cmd = ["dotnet", str(output / "SearchWeb.dll"), "--live", sys.executable]
    env = {key: os.environ[key] for key in ("PATH", "HOME", "DOTNET_ROOT") if key in os.environ}
    env.update(HTTPS_PROXY="http://route.invalid:8080", SSL_CERT_FILE=str(script),
               OPENROUTER_API_KEY="canary", OLLAMA_API_KEY="canary", NO_PROXY="*")
    ready = output / "ready"
    for change in ({"HTTPS_PROXY": ""}, {"HTTPS_PROXY": "unknown://route.invalid:123"},
                   {"HTTPS_PROXY": "http://canary@route.invalid:123"},
                   {"https_proxy": "http://other.invalid:123"}, {"SSL_CERT_FILE": ""}):
        run = subprocess.run(cmd, env={**env, **change}, capture_output=True, timeout=10)
        if run.returncode != 2 or b"canary" in run.stdout + run.stderr or ready.exists():
            raise AssertionError("Unsafe transport accepted or disclosed")

    for cancel in (True, False):
        with subprocess.Popen(cmd, env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT) as proc:
            try:
                deadline = time.monotonic() + 10
                while not ready.exists() or not ready.stat().st_size:
                    if proc.poll() is not None or time.monotonic() >= deadline:
                        raise AssertionError("Isolated child did not signal readiness")
                    time.sleep(.02)
                pid = int(ready.read_text())
                ready.unlink()
                if cancel:
                    proc.send_signal(signal.SIGINT)
                trace, _ = proc.communicate(timeout=5 if cancel else 20)
                if (proc.returncode != (130 if cancel else 1) or b"canary" in trace
                        or b"route.invalid" in trace or Path(f"/proc/{pid}").exists()
                        or not cancel and b"Search process timed out" not in trace):
                    raise AssertionError("Unexpected termination, information leak or surviving child")
            finally:
                if proc.poll() is None:
                    proc.kill()
    print("PASS: required transport, child isolation, cancellation, timeout and reaping")
