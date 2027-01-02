"""Linux CI only. Freeze this test's own child while its deferred FK waits inside COMMIT."""
import os
from pathlib import Path
import re
import select
import signal
import subprocess
import sys
import time

root = Path(os.environ["AGENTFLETCH_TEST_CLUSTER"])
if (sys.argv[1] not in ("/usr/lib/postgresql/18/bin/psql", "/usr/lib/postgresql/16/bin/psql")
        or not re.fullmatch(r"/tmp/agentfletch-pg\.[A-Za-z0-9]{10}", str(root)) or root.is_symlink()
        or root.stat().st_uid != os.getuid() or root.stat().st_mode & 0o777 != 0o700):
    raise RuntimeError("expected disposable PostgreSQL fixture")
runner = ["dotnet", "tests/AgentFletch.PostgreSqlTests/bin/Debug/net10.0/AgentFletch.PostgreSqlTests.dll"]


def exercise(mode):
    subprocess.run(runner, env=dict(os.environ, AGENTFLETCH_TEST_MODE=mode), timeout=25, check=True)


def window(mode, key, finish, proof):
    command = [sys.argv[1], "-XqAtw", "-h", str(root), "-p", "55432", "-U", "af_app",
               "-v", "ON_ERROR_STOP=1", "-d", "fletch"]
    with subprocess.Popen(command, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                          env={"HOME": str(root), "LC_ALL": "C.UTF-8"}, text=True) as gate:
        def query(sql):
            gate.stdin.write(sql + "\n")
            gate.stdin.flush()
            if not select.select([gate.stdout], [], [], 5)[0]:
                raise TimeoutError("gate did not answer")
            value = gate.stdout.readline()
            if not value:
                raise RuntimeError("gate disconnected")
            return value.strip()

        blocker = int(query(f"BEGIN; UPDATE coordination.parent SET id = id + 10 WHERE id = {key}; SELECT pg_backend_pid();"))
        with subprocess.Popen(runner, env=dict(os.environ, AGENTFLETCH_TEST_MODE=mode)) as writer:
            try:
                # Invalidate the statistics snapshot on every read in this long transaction.
                deadline = time.monotonic() + 20
                while time.monotonic() < deadline:
                    if writer.poll() is not None:
                        raise RuntimeError("writer exited before COMMIT")
                    pid = query("""DO $$ BEGIN PERFORM pg_stat_clear_snapshot(); END $$;
                        SELECT COALESCE((SELECT pid FROM pg_stat_activity
                        WHERE datname=current_database() AND usename=current_user AND state='active'
                        AND application_name='af_commit_child' AND upper(trim(query)) IN ('COMMIT','COMMIT;')
                        AND pg_backend_pid()=ANY(pg_blocking_pids(pid))),0);""")
                    if int(pid) > 0 and int(pid) != blocker:
                        break
                    time.sleep(0.03)
                else:
                    raise TimeoutError("no blocked COMMIT")
                # Signal only our unreaped subprocess. No signal targets a database PID.
                writer.send_signal(signal.SIGSTOP)
                deadline = time.monotonic() + 3
                while time.monotonic() < deadline:
                    event = os.waitid(os.P_PID, writer.pid, os.WSTOPPED | os.WNOHANG)
                    if event and event.si_code == os.CLD_STOPPED and event.si_status == signal.SIGSTOP:
                        break
                    time.sleep(0.01)
                else:
                    raise TimeoutError("child did not stop")
                if query(f"""DO $$ BEGIN PERFORM pg_stat_clear_snapshot(); END $$;
                    SELECT EXISTS(SELECT FROM pg_stat_activity WHERE pid={int(pid)}
                    AND application_name='af_commit_child' AND state='active'
                    AND upper(trim(query)) IN ('COMMIT','COMMIT;')
                    AND pg_backend_pid()=ANY(pg_blocking_pids(pid)));""") != "t":
                    raise RuntimeError("writer was not blocked")
                if query(f"{finish}; SELECT pg_backend_pid();") != str(blocker):
                    raise RuntimeError("gate changed")
                exercise(proof)
                print(f"Queue {mode}: COMMIT blocked, stopped writer, independent {proof} verified", flush=True)
            finally:
                writer.kill()
                writer.wait(timeout=5)
            if writer.returncode != -signal.SIGKILL:
                raise RuntimeError("writer processed a response")


exercise("prepare")
window("reject", 1, "COMMIT", "absent")
window("confirm", 2, "ROLLBACK", "proof")
