"""Drive the installed console as separate processes. No access to library internals."""
from collections import Counter
import json
import signal
from pathlib import Path
from queue import Queue
import subprocess
from threading import Thread
import time


def check(condition, evidence):
    if not condition:
        raise AssertionError(evidence)


class Console:
    def __init__(self, dll, root=None):
        self.dll = dll
        args = ["dotnet", str(dll), "--audit"]
        if root:
            args += ["--open", root]
        self.process = subprocess.Popen(args, text=True, stdin=subprocess.PIPE, stdout=subprocess.PIPE)
        self.output = Queue()
        self.lines = []
        self.crashed = False

        def receive():
            for line in self.process.stdout:
                self.output.put(line.rstrip())
            self.output.put(None)

        Thread(target=receive, daemon=True).start()

    def __enter__(self):
        try:
            self.until("Ready")
            self.root = self.lines[0].split()[1]
            sessions = self.dll.parent / "sessions"
            self.directory = sessions / (sessions / (self.root + ".session")).read_text()
            return self
        except BaseException:
            self.kill()
            raise

    def kill(self):
        self.process.kill()
        self.process.wait(timeout=10)

    def crash(self):
        check(self.process.poll() is None, self.process.returncode)
        self.kill()
        check(self.process.returncode == -signal.SIGKILL, self.process.returncode)
        self.crashed = True

    def __exit__(self, error, *_):
        try:
            if error is None and not self.crashed:
                check(self.process.poll() is None, ("Unexpected early exit", self.process.returncode, self.lines[-10:]))
                self.send("quit")
                self.until("Bye")
                code = self.process.wait(timeout=25)
                check(code == 0, (code, self.lines[-10:]))
        finally:
            if self.process.poll() is None:
                self.kill()
            self.process.stdin.close()
            self.process.stdout.close()

    def until(self, prefix):
        deadline = time.monotonic() + 30
        while True:
            line = self.output.get(timeout=max(0, deadline - time.monotonic()))
            check(line is not None, self.lines[-10:])
            if not line.startswith("Audit ") and line != "Ready":
                print(line, flush=True)
                self.lines.append(line)
            if line.startswith(prefix):
                return line

    def send(self, command):
        if command != "audit":
            print(">", command, flush=True)
        self.process.stdin.write(command + "\n")
        self.process.stdin.flush()

    def command(self, command, expect=None):
        self.send(command)
        result = self.until(expect) if expect else None
        self.until("Ready")
        return result

    def prompt(self, command):
        self.command(command)
        self.command("join")

    def wait(self, predicate=lambda state: True):
        deadline = time.monotonic() + 20
        while True:
            state = json.loads(self.command("audit", "Audit ")[6:])
            if predicate(state):
                return state
            check(time.monotonic() < deadline, state)
            time.sleep(.08)

    def receipts(self, *expected):
        # One specification per assignment in creation order. Within an
        # assignment independent destinations can race. Default to Completed.
        count = sum(len(spec.split()) for spec in expected)
        state = self.wait(lambda s: len(s["Tree"]["Receipts"]) >= count and
                          all(r["Status"] != "Running" for r in s["Tree"]["Receipts"]) and
                          all(t["ActiveRunId"] is None for t in s["Threads"]))
        receipts = state["Tree"]["Receipts"]
        check(len(receipts) == count == len({r["Delivery"]["DeliveryId"] for r in receipts})
              == len({r["RunId"] for r in receipts}), state)
        threads = {t["Id"]: t for t in state["Threads"]}
        check(len(threads) == len(state["Tree"]["Tasks"]) + 1, state)
        expected_replies = []
        check(len(state["Tree"]["Tasks"]) == len(expected), state)
        for task, spec in zip(state["Tree"]["Tasks"], expected):
            link = task["Link"]
            owned = [r for r in receipts if r["Delivery"]["TaskId"] == link["TaskId"]]
            actual = Counter((r["Delivery"]["Kind"], r["Status"]) for r in owned)
            wanted = Counter((k, status or "Completed") for k, _, status in
                             (part.partition(":") for part in spec.split()))
            check(actual == wanted, (actual, wanted, state))
            for receipt in owned:
                delivery = receipt["Delivery"]
                destination = link["ChildThreadId"] if delivery["Kind"] in ("Start", "Answer") else self.root
                check(delivery["ToThreadId"] == destination, receipt)
                if delivery["Kind"] == "Result":
                    reply = result_reply(task, receipt, threads[self.root])
                    if reply:
                        expected_replies.append("Lead " + reply)
            check(link["RootThreadId"] == link["ParentThreadId"] == self.root and
                  threads[link["ChildThreadId"]]["Users"] == 0 and
                  any(c["CallId"] == link["CallId"] and c["RunId"] == link["ParentRunId"]
                      for c in threads[self.root]["Calls"]), state)
        for receipt in receipts:
            delivery = receipt["Delivery"]
            runs = threads[delivery["ToThreadId"]]["Runs"]
            check([r for r in runs if r["DeliveryId"] == delivery["DeliveryId"]] ==
                  [dict(Id=receipt["RunId"], Status=receipt["Status"], DeliveryId=delivery["DeliveryId"])], state)
            print(delivery["Kind"], delivery["TaskId"], delivery["DeliveryId"], receipt["RunId"], receipt["Status"])
        start = len(self.lines)
        self.command("status")
        actual_replies = [l for l in self.lines[start:] if l.startswith(("Lead Received ", "Lead Backlog ready"))]
        check(Counter(actual_replies) == Counter(expected_replies), (actual_replies, expected_replies))
        return state

    def gate(self, name):
        prefix = "Gate " + name
        return next((line for line in self.lines if line.startswith(prefix)), None) or self.until(prefix)

    def reject_pi(self, fixture, child):
        if fixture:
            subprocess.run(["dotnet", str(fixture), "reject-child", str(self.directory), child],
                           check=True, timeout=30)


def result_reply(task, receipt, parent):
    objective = task["Brief"]["Objective"]
    status = {"fail": "Failed", "two": "Cancelled", "marker": "Interrupted"}.get(objective, "Completed")
    outcome = dict(Status=status, Text="Peru." if status == "Completed" else None,
                   Failure="Model" if status == "Failed" else None)
    check(task["Status"] == status and task["Outcome"] == receipt["Delivery"]["Outcome"] == outcome, receipt)
    reply = {"backlog": "Backlog ready.", "fail": "Received Failed.", "two": "Received Cancelled.",
             "marker": "Received Interrupted."}.get(objective, "Received Completed Peru.")
    texts = [m["Text"] for m in parent["Replies"] if m["RunId"] == receipt["RunId"]]
    if receipt["Status"] == "Interrupted":
        check(not texts, texts)
        return None
    check(texts == [reply], (receipt, texts))
    return reply


def clarification(dll, fixture, mode):
    with Console(dll) as c:
        c.prompt(mode)
        state = c.receipts("Start Question")
        tree = state["Tree"]
        task, = tree["Tasks"]
        link = task["Link"]
        check(not task["ContinueParent"] and task["Status"] == "WaitingForParent" and
              [r["Delivery"]["Kind"] for r in tree["Receipts"]] == ["Start", "Question"] and
              len(state["Threads"][0]["Runs"]) == 2, state)
        c.command("status", "Lead Which city?")
        check(not any(link["ChildThreadId"] in line for line in c.lines), c.lines)
        c.command("probe", "Rejected child access")
        c.reject_pi(fixture, link["ChildThreadId"])
        c.command("observe " + link["TaskId"], "Granted")
        view = json.loads(c.command("read", "View ")[5:])
        check(view["OpenQuestion"] == task["OpenQuestion"] and view["TaskId"] == link["TaskId"], view)
        c.prompt("Lima")
        state = c.receipts("Start Question Answer Result")
        receipts = state["Tree"]["Receipts"]
        check([r["Delivery"]["Kind"] for r in receipts] == ["Start", "Question", "Answer", "Result"]
              and receipts[2]["Delivery"]["QuestionId"] == task["OpenQuestion"]["QuestionId"]
              and all(r["Status"] == "Completed" for r in receipts)
              and receipts[3]["Delivery"]["Outcome"]["Text"] == "Peru.", state)
        c.command("status", "Lead Received Completed Peru")
        check(sum(l.startswith("Native lookup ") for l in c.lines) ==
              sum(l.startswith("HTTP result ") for l in c.lines) == 1, c.lines)
        c.command("revoke")
        c.command("read", "Denied")


def ownership(dll):
    with Console(dll) as c:
        c.command("transfer")
        c.gate("parent")
        before = c.wait()
        c.command("abort", "Denied during handoff")
        check(c.wait() == before, "Handoff abort mutated delegation root")
        c.command("compete", "Competing prompt rejected")
        c.command("release parent")
        c.command("join")
        starts = [l.split() for l in c.lines if l.startswith("Begin ")]
        ends = [l.split() for l in c.lines if l.startswith("End ")]
        check(len(starts) == len(ends) == len({s[1] for s in starts}) == 3 and
              len({s[2] for s in starts}) == 1 and starts[0][2] != c.root and
              [s[1] for s in starts] == [e[1] for e in ends if e[2] == "Completed"] and
              [l for l in c.lines if l.startswith("Owner ")] ==
              ["Owner lead -> reviewer", "Owner reviewer -> lead"], c.lines)
        c.prompt("backlog")
        c.gate("wake")
        before = c.wait()
        c.command("resume", "Denied")
        c.command("join")
        check(c.wait() == before, "Resume changed an active receiver")
        c.command("queue")
        c.command("release wake")
        c.wait(lambda s: len(s["Threads"][0]["Runs"]) == 3 and not s["Threads"][0]["ActiveRunId"])
        c.command("status", "Lead Queued input processed")
        check("Host queued input" in c.lines, c.lines)
        c.prompt("continue")
        c.gate("continue")
        c.wait(lambda s: any(r["Delivery"]["Kind"] == "ContinueParent" and r["Status"] == "Completed"
                             for r in s["Tree"]["Receipts"]))
        c.command("status", "Lead Independent progress")
        c.command("hold-hint")
        c.command("release continue")
        hint = c.gate("hint")
        notice, = c.wait()["Tree"]["Eligible"]
        check(hint == "Gate hint " + notice["DeliveryId"] and notice["Kind"] == "Result"
              and notice["ToThreadId"] == c.root, notice)
        c.command("abort", "Abort True")
        c.command("release hint")
        if "Stale host hint" not in c.lines:
            c.until("Stale host hint")
        paused = c.wait()["Tree"]
        check(paused["Paused"] and paused["Pending"] == [notice] and not paused["Eligible"], paused)
        c.prompt("resume")
        state = c.receipts("Start Result", "Start ContinueParent Result")
        check(state["Tree"]["Receipts"][-1]["Delivery"] == notice and c.lines.count("Stale host hint") == 1, state)
        check(state["Tree"]["Tasks"][1]["Status"] == "Completed", state)


def siblings(dll):
    with Console(dll) as c:
        for name in ("one", "two"):
            c.prompt(name)
            c.gate(name)
        state = c.wait()
        first, second = [task["Link"]["TaskId"] for task in state["Tree"]["Tasks"]]
        check(first != second and all(t["ActiveRunId"] for t in state["Threads"][1:]), state)
        c.command("observe " + first, "Granted")
        c.command("observe " + second, "Denied")
        c.command("probe")
        c.command("busy")
        c.gate("parent")
        c.command("abort")
        c.command("join")
        state = c.wait()
        check(state["Tree"]["Paused"] and state["Threads"][0]["Runs"][-1]["Status"] == "Cancelled"
              and all(t["Status"] == "Running" for t in state["Tree"]["Tasks"]), state)
        c.command("cancel " + c.root, "Denied")
        c.command("cancel " + second, "Cancel True")
        c.wait(lambda s: s["Tree"]["Tasks"][1]["Status"] == "Cancelled")
        view = json.loads(c.command("read", "View ")[5:])
        check(view["TaskId"] == first and view["Status"] == "Running" and second not in str(view), view)
        c.command("release one")
        state = c.receipts("Start", "Start:Cancelled")
        check(len(state["Tree"]["Pending"]) == 2 and not state["Tree"]["Eligible"] and
              sorted(r["Status"] for r in state["Tree"]["Receipts"]) == ["Cancelled", "Completed"], state)
        c.prompt("resume")
        state = c.receipts("Start Result", "Start:Cancelled Result")
        check(not state["Tree"]["Pending"] and sum(l.startswith("Native ") for l in c.lines) == 1, state)


def wake(dll):
    with Console(dll) as c:
        c.prompt("one")
        c.gate("one")
        c.command("busy")
        c.gate("parent")
        c.command("release one")
        state = c.wait(lambda s: s["Tree"]["Tasks"][0]["Status"] == "Completed")
        check(state["Threads"][0]["ActiveRunId"] and len(state["Tree"]["Pending"]) == 1
              and not state["Tree"]["Eligible"], state)
        c.command("release parent")
        c.command("join")
        c.receipts("Start Result")
        c.command("manual")
        c.prompt("fail")
        state = c.receipts("Start Result", "Start:Failed")
        check(state["Tree"]["Receipts"][-1]["Status"] == "Failed" and not state["Tree"]["Eligible"], state)
        notice, = state["Tree"]["Pending"]
        key = notice["DeliveryId"]
        root = c.root
    with Console(dll, root) as c:
        state = c.wait()
        check(state["Tree"]["Pending"] == [notice] and not state["Tree"]["Eligible"], state)
        c.command("wake " + key, "Wake True")
        c.command("wake " + key, "Wake False")
        state = c.receipts("Start Result", "Start:Failed Result")
        check(state["Tree"]["Receipts"][-1]["Delivery"] == notice and not state["Tree"]["Pending"], state)
    with Console(dll, root) as c:
        c.command("wake " + key, "Wake False")
        check(c.receipts("Start Result", "Start:Failed Result")["Tree"]["Receipts"] == state["Tree"]["Receipts"], state)


def interrupted_wake(dll):
    with Console(dll) as c:
        c.prompt("backlog")
        c.gate("wake")
        before = c.wait()
        root = c.root
        task, = before["Tree"]["Tasks"]
        child = before["Threads"][1]
        marker = c.directory / ("lookup-" + child["Id"])
        call, = child["Calls"]
        expected = (call["CallId"] + "\n").encode()
        start, receiving = before["Tree"]["Receipts"]
        run = receiving["RunId"]
        check(receiving["Status"] == "Running" and receiving["Delivery"]["Kind"] == "Result"
              and receiving["Delivery"]["TaskId"] == task["Link"]["TaskId"]
              and before["Threads"][0]["ActiveRunId"] == run and not before["Tree"]["Pending"], before)
        c.crash()
        check(marker.read_bytes() == expected, marker)
    with Console(dll, root) as c:
        check(c.wait() == before, "Reopen changed active receipt")
        c.command("recover-wake " + run, "Denied")
        c.command("recover-wake " + start["RunId"] + " confirmed", "Denied")
        check(c.wait() == before, "Unauthorized recovery changed receipt")
        c.command("recover-wake " + run + " confirmed", "Recovery Interrupted")
        interrupted = c.receipts("Start Result:Interrupted")
        tree = interrupted["Tree"]
        check(tree["Paused"] and not tree["Pending"] and not tree["Eligible"] and
              tree["Receipts"] == [start, dict(receiving, Status="Interrupted")], tree)
        c.prompt("resume")
        resumed = c.receipts("Start Result:Interrupted")
        check(resumed["Tree"] == dict(tree, Paused=False) and resumed["Threads"] == interrupted["Threads"], resumed)
    with Console(dll, root) as c:
        check(c.receipts("Start Result:Interrupted") == resumed and marker.read_bytes() == expected, resumed)


def crash(dll):
    with Console(dll) as c:
        c.prompt("marker")
        if "Marker flushed" not in c.lines:
            c.until("Marker flushed")
        marker = c.directory / "marker"
        root = c.root
        c.crash()
        check(marker.read_bytes() == b"Lima\n", root)
    with Console(dll, root) as c:
        before = c.wait()
        check(before["Threads"][1]["Calls"][0]["Status"] == "Executing", before)
        c.command("recover", "Recovery Interrupted")
        c.command("resume", "Denied")
        held = c.receipts("Start:Interrupted")
        check(held["Holds"] == 1 and len(held["Tree"]["Pending"]) == 1 and not held["Tree"]["Eligible"]
              and held["Tree"]["Receipts"][0]["Status"] == "Interrupted", held)
        c.command("clear", "Clear True")
        state = c.receipts("Start:Interrupted Result")
        check(state["Holds"] == 0 and state["Tree"]["Receipts"][1]["Status"] == "Completed"
              and state["Tree"]["Receipts"][1]["Delivery"] == held["Tree"]["Pending"][0], state)
    with Console(dll, root) as c:
        reopened = c.receipts("Start:Interrupted Result")
        check(reopened == state and marker.read_bytes() == b"Lima\n", reopened)


def verify(dll, fixture):
    start = time.monotonic()
    ownership(dll)
    for mode in ("linked", "clarify"):
        clarification(dll, fixture, mode)
    siblings(dll)
    wake(dll)
    interrupted_wake(dll)
    crash(dll)
    print(f"PASS: delegation console, HTTP, SQLite and independent restart ({time.monotonic() - start:.1f}s)")
