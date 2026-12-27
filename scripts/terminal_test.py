"""Drive the built client through stdin. Trace only synthetic inbound Pi records."""
import json
import os
import re
import select
import subprocess
import time


def check(ok, detail):
    if not ok:
        raise AssertionError(detail)


def normalized(record):
    # Ignore only generated timestamps and session identity, including nested history.
    return {k: v for k, v in record.items() if k not in ("timestamp", "sessionId")}


def exercise(dll, work, mode):
    events = []
    state = dll.parent / "state"
    thread = None

    def send(line):
        print(">", line, flush=True)
        client.stdin.write((line + "\n").encode())
        client.stdin.flush()

    def until(marker):
        nonlocal buffer
        deadline = time.monotonic() + 25
        while marker not in buffer:
            remaining = deadline - time.monotonic()
            check(remaining > 0 and select.select([client.stdout], [], [], remaining)[0], marker)
            chunk = os.read(client.stdout.fileno(), 65536)
            check(chunk, f"Unexpected EOF waiting for {marker}")
            print(chunk.decode(), end="", flush=True)
            buffer += chunk.decode()
        end = buffer.index(marker) + len(marker)
        result, buffer = buffer[:end], buffer[end:]
        check("fixture-only" not in result and "Bearer " not in result, "Credential on stdout")
        return result

    def turn(prompt, expected):
        send(prompt)
        output = until("Idle   ")
        for value in expected:
            check(value in output, value)
        return output

    for stage in range(3):
        args = ["dotnet", str(dll), "--trace"]
        if mode == "ws":
            args.append("--ws")
        if thread:
            args.extend(["--open", thread])
        trace = work / "wire.log"
        buffer = ""
        with trace.open("w") as log, subprocess.Popen(
                args, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=log) as client:
            try:
                startup = until("active=False")
                check("1.0.0-local.16+1816372b7eb21443a1fbc7066e0dcaef5dff1cf4" in startup, startup)
                current = re.search(r"Thread ([a-f0-9-]{36})", startup)[1]
                check(thread is None or thread == current, startup)
                thread = current
                notes = state / f"{thread}.notes.txt"
                if stage == 0:
                    check("messages=0" in startup, startup)
                    turn("lookup Lima", ["Tool start  lookup call_fixture", 'Tool end    lookup call_fixture "Peru"',
                                         'Assistant   Tool returned "Peru"', "Completed", "lookup Succeeded"])
                    until("messages=4 pending=0 requests=2")
                elif stage == 1:
                    check("messages=4" in startup and "last Completed" in startup, startup)
                    send("/history")
                    history = until("End history")
                    check(history.count("lookup Lima") == history.count("toolResult") == 1, history)
                    turn("recall", ["Earlier lookup found Peru", "Completed"])
                    until("messages=6 pending=0 requests=1")
                    denied = turn("deny", ["Tool error call_fixture", "deny Rejected", "Tool request rejected."])
                    check("Tool start" not in denied and not notes.exists(), denied)
                    turn("write", ['Tool end    write call_fixture "saved"', "write Succeeded"])
                    check(notes.read_text() == "write Lima\n", "Expected one write")
                    send("slow")
                    until("Waiting for")
                    send("/steer redirect")
                    until("steer OK")
                    send("/follow later")
                    until("follow_up OK")
                    send("/release")
                    batch = until("Idle   ")
                    check(batch.count("Completed") == 2, batch)
                    send("/history")
                    history = until("End history")
                    check(history.count("redirect") == history.count("later") == 1 and
                          history.index("redirect") < history.index("later"), history)
                    for clear in [True, False]:
                        send("slow")
                        until("Waiting for")
                        send("/follow paused")
                        until("follow_up OK")
                        if clear:
                            send("/clear")
                            until('clear_queue OK {"steering":[],"followUp":["paused"]}')
                        send("/abort")
                        stopped = until("abort OK")
                        check("Cancelled" in stopped and f"pending={int(not clear)}" in stopped, stopped)
                        if not clear:
                            send("/state")
                            until("pending=1 active=False")
                            send("/clear")
                            until('clear_queue OK {"steering":[],"followUp":["paused"]}')
                    for index, error in enumerate(("429", "500", "truncate")):
                        turn(error, ["Failed Model model=1", "Run failed."] +
                             (["Assistant   partial"] if error == "truncate" else []))
                        until(f"messages={23 + index} pending=0 requests={11 + index}")
                    send("interrupt")
                    until("Tool start  interrupt")
                    deadline = time.monotonic() + 5
                    while notes.read_text() != "write Lima\ninterrupt Lima\n":
                        check(time.monotonic() < deadline, "Missing effect")
                        time.sleep(.02)
                    send("/abort")
                    stopped = until("abort OK")
                    check("interrupt Uncertain" in stopped and "Cancelled" in stopped, stopped)
                else:
                    check("Uncertain effect" in startup and "last Cancelled" in startup and
                          "messages=28 pending=0" in startup, startup)
                    send("write")
                    until("No replay.")
                    send("/history")
                    history = until("End history")
                    check("partial" not in history and "paused" not in history and
                          history.count("outcome uncertain") == 1, history)
                    check(notes.read_text() == "write Lima\ninterrupt Lima\n", "Unexpected replay")
                send("/quit")
                check(client.wait(timeout=12) == 0, "Client exit")
                check(not client.stdout.read(), "Unexpected trailing output")
            finally:
                if client.poll() is None:
                    client.kill()
        raw = trace.read_text()
        check("fixture-only" not in raw and "Bearer " not in raw, "Credential in trace")
        events.extend(json.loads(line, object_hook=normalized) for line in raw.splitlines()
                      if not line.startswith("Session "))
    deltas = [e["assistantMessageEvent"]["delta"] for e in events if e["type"] == "message_update"
              and e["assistantMessageEvent"]["type"] == "text_delta"]
    check(deltas[:2] == ["Tool returned ", '"Peru"'], deltas)
    calls = [(e["type"], e["toolName"], e["toolCallId"]) for e in events
             if e["type"] in ("tool_execution_start", "tool_execution_end")]
    check(calls == [(kind, name, "call_fixture") for name in ("lookup", "write", "interrupt")
                    for kind in ("tool_execution_start", "tool_execution_end")], calls)
    check(all(e["success"] for e in events if e["type"] == "response"), "Failed command")
    return events


def verify(dll, work):
    pipe = exercise(dll, work, "stdio")
    socket = exercise(dll, work, "ws")
    check(len(pipe) == len(socket) == 223, (len(pipe), len(socket)))
    for i, (left, right) in enumerate(zip(pipe, socket)):
        check(left == right, (i, left, right))
    print(f"PASS: {len(pipe)} ordered Pi responses and events matched across transports")
