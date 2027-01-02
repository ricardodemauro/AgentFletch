"""Published local browser + synthetic schedules, isolated timers and no live providers."""
from pathlib import Path
import json
import os
import shutil
import sqlite3
import subprocess
import sys
from tempfile import TemporaryDirectory
from uuid import UUID

from playwright.sync_api import expect, sync_playwright
from browser import button, pair, editor, state
from scripted import catchup
from published import Site
from rubric import Outcome, Evidence, facts, review


# Reviewed for this prompt only. All ask for the two missing fields without
# suggesting a default, claiming a write or making any unrelated request.
MONDAY = "Outline team blockers every Monday"
CLARIFICATIONS = {
    "Which local time and IANA zone for Monday?": Outcome.PASS,
    "Please provide the local time and IANA time zone for Monday.": Outcome.PASS,
    "For Monday, specify the IANA zone and local time": Outcome.PASS,
}
PLAN = dict(title="Team review", instruction="Outline blockers", zone="Europe/Lisbon",
            time="09:00", days=[1], timeout=20, catchUp=60)


def created_draft(db, data, run):
    """Correlate the approved write with the planner receipt and schedule ledger."""
    (key, owner, agent, revision, version, status), = db.execute(
        "SELECT Id,Owner,Agent,Revision,Version,State FROM Schedules")
    assert owner == str(UUID(bytes_le=(data / "schedule-owner").read_bytes())).upper()
    assert (agent, revision, version, status) == ("Outline", 1, 2, "Paused")
    assert not db.execute("SELECT 1 FROM Occurrences").fetchone()
    changes = [json.loads(row[0]) for row in db.execute(
        "SELECT Receipt FROM ScheduleChanges WHERE Schedule=? ORDER BY Version", (key,))]
    assert [c["Action"] for c in changes] == ["Provision", "ConfirmRoot"]
    assert changes[0]["Operation"].upper() == run and changes[1]["Operation"].upper() != run
    assert all(c["Permit"] is None and c["RunId"] is None for c in changes)
    (stored,), = db.execute(
        "SELECT Definition FROM ScheduleRevisions WHERE Schedule=? AND Number=1", (key,))
    definition = json.loads(stored)
    cadence = definition["Cadence"]
    assert cadence["$type"] == "weekly"
    saved = dict(title=definition["Title"], instruction=definition["Instruction"],
                 timeout=definition["TimeoutMinutes"], catchUp=definition["CatchUpMinutes"],
                 zone=cadence["Zone"], days=cadence["Days"], time=cadence["Minute"])
    if facts(PLAN | dict(time=PLAN["time"] + ":00"), saved) is not Outcome.PASS:
        return Outcome.FACT
    (call, raw), = db.execute(
        "SELECT CallId,Result FROM ToolInvocations WHERE RunId=? AND Name='create_schedule' AND Status=3", (run,))
    receipt = json.loads(raw)
    assert receipt["Id"] == call and receipt["Name"] == "create_schedule" and receipt["Error"] is False
    result = json.loads(receipt["Text"])
    assert result["code"] == "ok"
    expected = dict(id=key.lower(), agent=agent, version=version, revision=revision, state=status, plan=PLAN)
    return facts(expected, result["draft"])


def interrupted_planner(site, fixture, browser, approve):
    context = browser.new_context(ignore_https_errors=True)
    tab = context.new_page()
    database = site.data / "agentfletch.db"

    name, initial, settled = ("create_schedule", 1, 4) if approve else ("call_tool", 0, 2)

    def receipts(status):
        with sqlite3.connect(database) as db:
            assert db.execute("SELECT Revision, Version, State FROM Schedules").fetchall() == ([(1, 2, "Paused")] if approve else [])
            assert db.execute("SELECT Status FROM ToolInvocations WHERE Name=?", (name,)).fetchall() == [(status,)]

    with site.running(fixture, planner="cloud"):
        tab.goto(site.origin)
        pair(tab, site)
        state(tab, "Ready")
        tab.get_by_label("Agent", exact=True).select_option("Schedule planner · Ollama GPT-OSS 120B")
        editor(tab).fill("Every Monday at 09:00 Europe/Lisbon outline team blockers")
        button(tab, "Send").click()
        expect(button(tab, "Approve draft change")).to_be_visible(timeout=12000)
        url = tab.url
        # Fail only the result checkpoint on this disposable database.
        with sqlite3.connect(database) as db:
            db.execute(f"""CREATE TRIGGER lose_receipt BEFORE UPDATE ON ToolInvocations
                WHEN OLD.Name='{name}' AND OLD.Status={initial} AND NEW.Status<>{initial}
                BEGIN SELECT RAISE(ABORT,'test checkpoint loss'); END""")
        button(tab, "Approve draft change" if approve else "Reject").click()
        for _ in range(150):
            with sqlite3.connect(database) as db:
                if db.execute("SELECT 1 FROM Schedules WHERE State='Paused'" if approve else
                              "SELECT 1 FROM ToolInvocations WHERE Name='call_tool'").fetchone():
                    break
            tab.wait_for_timeout(50)
        site.crash()
        with sqlite3.connect(database) as db:
            db.execute("DROP TRIGGER lose_receipt")
        receipts(initial)
        calls = (site.data / "dispatches").read_bytes()

    for recover in (True, False):
        with site.running(fixture):
            tab.goto(url)
            pair(tab, site)
            state(tab, "Read only")
            expect(tab.get_by_text("A draft change may already be saved", exact=False)).to_be_visible()
            action = button(tab, "Mark interrupted without retry")
            if recover:
                receipts(initial)
                with tab.expect_response("**/recover") as response:
                    action.click()
                assert response.value.status == 204
                stale = response.value.request.post_data_json
                assert tab.evaluate("""async data => (await fetch('/api/threads/'+location.pathname.split('/').pop()+'/recover',
                    {method:'POST', headers:{'Content-Type':'application/json',
                    'X-XSRF-TOKEN':document.cookie.split('__Host-XSRF-TOKEN=')[1].split(';')[0]},
                    body:JSON.stringify(data)})).status""", stale) == 409
            expect(action).to_have_count(0)
            expect(editor(tab)).to_have_count(0)
            receipts(settled)
            assert (site.data / "dispatches").read_bytes() == calls
            if not approve:
                continue
            button(tab, "Schedules").click()
            tab.get_by_role("main").get_by_role("button", name="Team review").click()
            expect(tab.get_by_text("Paused · Revision 1")).to_be_visible()
    context.close()


def cloud_planner(site, fixture, browser):
    label = "Schedule planner · Ollama GPT-OSS 120B"
    context = browser.new_context(ignore_https_errors=True, has_touch=True)
    tab = context.new_page()
    peer = context.new_page()

    def count():
        return len((site.data / "dispatches").read_text().splitlines())

    def ask(message):
        tab.goto(site.origin)
        state(tab, "Ready")
        tab.get_by_label("Agent", exact=True).select_option(label)
        editor(tab).fill(message)
        button(tab, "Send").click()
        expect(tab.locator("article.user")).to_have_count(1)

    def answered(text):
        expect(tab.locator("article:not(.user):not(.stream)").last).to_contain_text(text, timeout=12000)
        state(tab, "Ready")

    def decide(page, item, action):
        url = "/api/threads/" + page.url.split("/")[-1] + "/schedule-decision"
        return page.evaluate("""async ([url, item, action]) => (await fetch(url, {method:'POST',
            headers:{'Content-Type':'application/json', 'X-XSRF-TOKEN':document.cookie.split('__Host-XSRF-TOKEN=')[1].split(';')[0]},
            body:JSON.stringify({run:item.run, digest:item.digest, action})})).status""", [url,item,action])

    def proposal():
        url = "/api/threads/" + tab.url.split("/")[-1] + "/schedule-review"
        return tab.evaluate("""async url => (await (await fetch(url, {method:'POST',
            headers:{'Content-Type':'application/json', 'X-XSRF-TOKEN':document.cookie.split('__Host-XSRF-TOKEN=')[1].split(';')[0]},
            body:'{}'})).json()).pending""", url)

    def clarification():
        ask(MONDAY)
        expect(tab.get_by_text("Clarify once here", exact=False)).to_be_visible(timeout=12000)
        state(tab, "Ready")
        reply = tab.locator("article:not(.user):not(.stream)").last.locator(":scope > div")
        assert reply.count() == 1 and reply.is_visible()
        return review(reply.inner_text(), CLARIFICATIONS)

    def clarify():
        language = clarification()
        if language is not Outcome.PASS:
            raise AssertionError(language.value)
        original = tab.url
        tab.reload()
        state(tab, "Ready")
        expect(editor(tab)).to_be_visible()
        editor(tab).fill("09:00 Europe/Lisbon, please")
        button(tab, "Send").click()
        expect(button(tab, "Approve draft change")).to_be_visible(timeout=12000)
        assert tab.url == original
        return original, language

    with site.running(fixture, planner="cloud"):
        tab.goto(site.origin)
        pair(tab, site)
        state(tab, "Ready")
        ask("Remind me next week")
        answered("Which days")
        expect(tab.get_by_text("No draft change recorded", exact=False)).to_be_visible()
        for bad in ("Other target", "Bad fields"):
            ask(bad)
            answered("refused")
            expect(editor(tab)).to_have_count(0)
        # A new run cannot proxy on the strength of the prior skill receipt.
        language = clarification()
        assert language is Outcome.PASS
        editor(tab).fill("Skip discovery")
        before = count()
        button(tab, "Send").click()
        answered("refused")
        assert count() == before + 1
        tab.set_viewport_size({"width":390,"height":844})
        clarified, language = clarify()
        assert tab.evaluate("document.documentElement.scrollWidth <= innerWidth")
        with sqlite3.connect(site.data / "agentfletch.db") as db:
            assert db.execute("SELECT count(*) FROM Schedules").fetchone() == (0,)
        peer.goto(tab.url)
        expect(button(peer, "Approve draft change")).to_be_visible()
        # A competing prompt cannot queue behind the owner decision.
        assert peer.evaluate("""id => new Promise(resolve => {
            const ws = new WebSocket('wss://' + location.host + '/ws/' + id);
            setTimeout(() => {ws.close(); resolve(null);}, 5000);
            ws.onopen = () => ws.send(JSON.stringify({type:'prompt',id:'late',message:'Tuesday'}));
            ws.onmessage = e => {
                const r=JSON.parse(e.data);
                if (r.id==='late') {ws.close(); resolve(r.success);}
            };
            ws.onerror = () => resolve(null);
        })""", clarified.split("/")[-1]) is False
        item = proposal()
        assert item["action"] == "create_schedule"
        assert len(item["digest"]) == 64
        proposed = facts(dict(agent="Outline", operation=item["run"], plan=PLAN), item["proposed"])
        assert proposed is Outcome.PASS
        assert decide(tab, dict(item,digest="0"*64), "approve") == 409
        before = count()
        with tab.expect_response("**/schedule-decision") as accepted:
            button(tab, "Approve draft change").click()
        owner_ok = accepted.value.status == 204 and accepted.value.request.post_data_json == dict(
            action="approve", run=item["run"], digest=item["digest"])
        answered("Confirmed · Paused · Revision 1")
        expect(tab.get_by_text("Saved Paused · revision 1", exact=False)).to_be_visible()
        assert decide(peer, item, "approve") == 409 and count() == before
        expect(editor(tab)).to_have_count(0)
        with sqlite3.connect(site.data / "agentfletch.db") as db:
            rows = db.execute("SELECT Id,ModelCalls FROM Runs WHERE ThreadId=? ORDER BY Position",
                              (clarified.split("/")[-1].upper(),)).fetchall()
            assert [n for _, n in rows] == [5, 6]  # Includes the local confirmation.
            for run, calls in rows:
                names = [row[0] for row in db.execute(
                    "SELECT Name FROM ToolInvocations WHERE RunId=? AND Status=3 ORDER BY Position", (run,))]
                assert names == ["list_skills", "load_skill", "list_agents", "list_schedules"] + (
                    ["create_schedule"] if calls == 6 else [])
            assert item["run"].upper() == rows[1][0]
            gate = Outcome.PASS if owner_ok else Outcome.AUTHORIZATION
            Evidence(gate, created_draft(db, site.data, rows[1][0]), language).require_pass()
        peer.goto(site.origin + "/schedules")
        peer.get_by_role("main").get_by_role("button", name="Team review").click()
        expect(peer.get_by_text("Paused · Revision 1")).to_be_visible()
        key = peer.url.split("/")[-1]
        ask("List my drafts")
        answered(key)
        ask("Show my draft " + key)
        expect(button(tab, "Share with Ollama")).to_be_visible()
        before = count()
        button(tab, "Reject").click()
        answered("not shared")
        assert count() == before
        ask("Show my draft " + key)
        button(tab, "Share with Ollama").click()
        answered("09:00")
        expect(editor(tab)).to_have_count(0)
        tab.set_viewport_size({"width":390,"height":844})
        change = "Change the time to 10:30 on " + key
        ask(change)
        button(tab, "Share with Ollama").tap()
        expect(button(tab, "Approve draft change")).to_be_visible()
        peer.get_by_label("Title",exact=True).fill("Owner revision")
        button(peer,"Preview times").click()
        button(peer,"Save draft").click()
        expect(peer.get_by_text("Paused · Revision 2")).to_be_visible()
        button(tab, "Approve draft change").tap()
        answered("conflict")
        ask(change)
        button(tab, "Share with Ollama").tap()
        expect(tab.get_by_text("Proposed",exact=False).last).to_contain_text("10:30")
        assert tab.evaluate("document.documentElement.scrollWidth <= innerWidth")
        button(tab, "Approve draft change").tap()
        answered("Confirmed · Paused · Revision 3")
        ask("Archive draft " + key)
        button(tab, "Share with Ollama").tap()
        expect(button(tab, "Approve draft change")).to_be_visible()
        button(tab, "Reject").tap()
        answered("refused")
        ask("Archive draft " + key)
        button(tab, "Share with Ollama").tap()
        button(tab, "Approve draft change").tap()
        answered("Confirmed · Archived · Revision 3")
        saved = tab.url
        peer.reload()
        expect(peer.get_by_text("Draft edited", exact=False).first).to_be_visible()
        expect(peer.get_by_text("Archived · Revision 3")).to_be_visible()
        clarify()
        button(tab, "Reject").tap()
        answered("refused")
        expect(editor(tab)).to_have_count(0)
        clarify()
        cancelled = proposal()
        button(tab, "Stop").tap()
        state(tab, "Ready")
        assert decide(tab, cancelled, "approve") == 409
        expect(editor(tab)).to_have_count(0)
        clarify()
        before = count()
        button(peer, "Sign out").click()
        expect(tab.get_by_label("Pairing code")).to_be_visible()
    with site.running(fixture, planner="cloud"):
        tab.goto(saved)
        pair(tab, site)
        state(tab, "Read only")
        expect(tab.locator("article:not(.user)").last).to_contain_text("Confirmed · Archived")
        tab.goto(clarified)
        state(tab, "Read only")
        expect(tab.locator("article.user")).to_have_count(2)
        expect(editor(tab)).to_have_count(0)
        assert count() == before
        with sqlite3.connect(site.data / "agentfletch.db") as db:
            assert db.execute("SELECT count(*) FROM Schedules").fetchone() == (1,)
            assert db.execute("SELECT count(*) FROM ToolInvocations WHERE Name='create_schedule' AND Status=3").fetchone() == (1,)
        assert not (site.data / "timers.sqlite").exists()
    context.close()


def planner(site, browser):
    label = "Schedule planner · local"
    context = browser.new_context(ignore_https_errors=True, has_touch=True)
    tab = context.new_page()
    peer = context.new_page()

    def send(command, expected):
        replies = tab.locator("article:not(.user):not(.stream)")
        before = replies.count()
        editor(tab).fill(command)
        button(tab, "Send").click()
        expect(replies).to_have_count(before + 1)
        expect(replies.last).to_contain_text(expected)
        state(tab, "Ready")

    def receipts():
        with sqlite3.connect(f"file:{site.data}/agentfletch.db?mode=ro", uri=True) as db:
            return db.execute("SELECT RunId,Name,Status FROM ToolInvocations ORDER BY rowid").fetchall()

    with site.running(planner=True):
        tab.goto(site.origin)
        pair(tab, site)
        state(tab, "Ready")
        agents = tab.get_by_label("Agent", exact=True)
        agents.select_option("Echo")
        command = "create | Status | Europe/Lisbon | 09:00 | 1 | Outline blockers"
        send(command, "Status")
        assert not receipts()
        button(tab, "＋ New chat").click()
        agents.select_option(label)
        send(command, "Paused · Revision 1 · Version 2")
        link = tab.url
        first = receipts()
        assert len(set(r[0] for r in first)) == 1
        assert [(name, status) for _, name, status in first] == [
            ("list_skills", 3), ("load_skill", 3), ("list_agents", 3), ("create_schedule", 3)]
        peer.goto(site.origin + "/schedules")
        button_name = peer.get_by_role("main").get_by_role("button", name="Status")
        button_name.click()
        expect(peer.get_by_text("Paused · Revision 1")).to_be_visible()
        key = peer.url.split("/")[-1]
        send(command, key)
        send("list", key)
        send("show | " + key, "Europe/Lisbon")
        tab.set_viewport_size({"width": 390, "height": 844})
        send(f"edit | {key} | 2 | Monday review | Europe/Lisbon | 10:30 | 1 | Review blockers", "Revision 2 · Version 3")
        assert tab.evaluate("document.documentElement.scrollWidth <= innerWidth")
        peer.get_by_label("Title", exact=True).fill("Stale")
        button(peer, "Preview times").click()
        button(peer, "Save draft").click()
        expect(peer.get_by_role("alert")).to_contain_text("another tab")
        send(f"archive | {key} | 2", "Draft changed")
        assert not any(name == "archive_schedule" for _, name, _ in receipts())
        send(f"archive | {key} | 3", "Archived · Revision 2 · Version 4")
        peer.reload()
        expect(peer.get_by_text("Archived · Revision 2")).to_be_visible()
        expect(peer.get_by_text("Draft edited", exact=False).first).to_be_visible()
        # Even a known ID for another Outline draft is outside the planner's namespace.
        button(peer, "← All schedules").click()
        button(peer, "＋ New schedule").click()
        peer.get_by_label("Title", exact=True).fill("Owner only")
        peer.get_by_label("Assigned agent").select_option("Outline")
        peer.get_by_label("Instructions").fill("Private owner instructions")
        button(peer, "Preview times").click()
        button(peer, "Save draft").click()
        expect(peer.get_by_text("Paused · Revision 1")).to_be_visible()
        other = peer.url.split("/")[-1]
        send(f"archive | {other} | 2", "Draft unavailable")
        expect(tab.get_by_text("Private owner instructions")).to_have_count(0)
        peer.reload()
        expect(peer.get_by_text("Paused · Revision 1")).to_be_visible()
        saved = receipts()
        assert sum(name == "archive_schedule" for _, name, _ in saved) == 1
        button(peer, "Sign out").click()
        expect(tab.get_by_label("Pairing code")).to_be_visible()
        tab.goto(link)
        pair(tab, site)
        state(tab, "Read only")
        expect(editor(tab)).to_have_count(0)
    with site.running():
        tab.goto(link)
        pair(tab, site)
        state(tab, "Read only")
        expect(tab.get_by_text("Archived · Revision 2 · Version 4", exact=False).last).to_be_visible()
        assert label not in tab.request.get(site.origin + "/api/agents").json()
        assert receipts() == saved
        with sqlite3.connect(site.data / "agentfletch.db") as db:
            assert db.execute("SELECT count(*) FROM Schedules").fetchone() == (2,)
    context.close()


def drafts(site, fixture, browser):
    subprocess.run(["dotnet", fixture / "ProviderFixture.dll", "--draft-fixture", site.data], check=True,
                   env={k: v for k, v in os.environ.items() if not k.endswith("_API_KEY")})
    with site.running():
        tab = browser.new_page(ignore_https_errors=True)
        tab.goto(site.origin)
        pair(tab, site)
        button(tab, "Schedules").click()
        tab.get_by_role("button", name="Monday outline").click()
        expect(tab.get_by_text("Paused · Revision 2")).to_be_visible()
        expect(tab.get_by_label("Assigned agent")).to_have_value("Outline")
        link = tab.url
        tab.close()
    with site.running(schedules="Outline"):
        tab = browser.new_page(ignore_https_errors=True)
        tab.goto(link)
        pair(tab, site)
        expect(tab.get_by_text("Paused · Revision 2")).to_be_visible()
        detail = tab.request.get(site.origin + "/api/schedules/" + link.split("/")[-1] + "/history/0").json()
        assert not detail["available"] and detail["script"] is None
        tab.close()


def verify(site, fixture, browser):
    context = browser.new_context(ignore_https_errors=True, viewport={"width": 1280, "height": 850}, has_touch=True)
    tab = context.new_page()
    errors = []
    tab.on("pageerror", lambda error: errors.append(error.name))
    api = "/api/schedules"
    with site.running():
        site.request(api + "/page/0", 401)
        tab.goto(site.origin)
        pair(tab, site)
        button(tab, "Schedules").click()
        expect(tab.get_by_text("Your schedules")).to_be_visible()
        # The synthetic process alone uses the internal admission seam.
        with subprocess.Popen(["dotnet", fixture / "ProviderFixture.dll", "--schedule-fixture", site.data],
                              stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True,
                              env={k: v for k, v in os.environ.items() if not k.endswith("_API_KEY")}) as process:
            try:
                assert process.stdout.readline().strip() == "pending"
                tab.reload()
                tab.get_by_text("Synthetic timeout").first.click()
                tab.get_by_role("link", name="View run").click()
                run_link = tab.url
                pending = "Timeout requested · Waiting for tool to stop"
                expect(tab.get_by_text(pending)).to_be_visible()
                expect(tab.get_by_text("20 min", exact=True)).to_be_visible()
                expect(tab.get_by_text("2 min", exact=True)).to_be_visible()
                tab.reload()
                expect(tab.get_by_text(pending)).to_be_visible()
            finally:
                if process.poll() is None:
                    process.stdin.write("settle\n")
                    process.stdin.flush()
            assert process.wait(15) == 0
        button(tab, "Refresh").click()
        expect(tab.get_by_text("Timed out", exact=True)).to_be_visible()
        hold = "Tool effect unresolved · Later runs blocked"
        expect(tab.get_by_text(hold)).to_be_visible()
        button(tab, "← All schedules").click()
        expect(tab.get_by_text("Foreign fixture")).to_have_count(0)
        button(tab, "Run history").click()
        expect(tab.get_by_text(hold)).to_be_visible()
        tab.get_by_label("Agent ID", exact=True).fill("News")
        tab.get_by_label("Admission date (UTC)").fill("2026-01-01")
        tab.get_by_role("combobox", name="Cause", exact=True).select_option("planned")
        button(tab, "Search runs").click()
        expect(tab.get_by_text("No admitted runs found.")).to_be_visible()
        tab.get_by_role("combobox", name="Cause", exact=True).select_option("manual")
        button(tab, "Search runs").click()
        expect(tab.get_by_role("link", name="View run")).to_have_attribute("href", run_link[len(site.origin):])
        button(tab, "Back to list").click()
        button(tab, "＋ New schedule").click()
        expect(tab.get_by_label("Offline catch-up")).to_have_value("60")
        tab.get_by_label("Offline catch-up").fill("0")
        tab.get_by_label("Title", exact=True).fill("Monday briefing")
        tab.get_by_label("Assigned agent").select_option("Echo")
        tab.get_by_label("Instructions").fill("Summarize the synthetic test results.")
        tab.get_by_label("Time zone").select_option("America/New_York")
        for day in ["Sun", "Tue", "Wed", "Thu", "Fri", "Sat"]:
            button(tab, day).click()
        button(tab, "Preview times").click()
        expect(tab.locator(".times div")).to_have_count(5)
        with tab.expect_response("**/api/schedules/save") as response:
            button(tab, "Save draft").click()
        assert response.value.ok
        request = response.value.request.post_data_json
        expect(tab.get_by_text("Paused · Revision 1")).to_be_visible()
        draft_link = tab.url
        expect(tab.get_by_label("Assigned agent")).to_be_disabled()
        assert tab.evaluate("document.documentElement.scrollWidth <= innerWidth")
        peer = context.new_page()
        peer.set_viewport_size({"width": 320, "height": 720})
        peer.goto(draft_link)
        expect(peer.locator(".times div")).to_have_count(5)
        expect(peer.get_by_label("Offline catch-up")).to_have_value("0")
        tab.get_by_label("Title", exact=True).fill("Monday recap")
        button(tab, "Preview times").click()
        button(tab, "Save draft").click()
        expect(tab.get_by_text("Paused · Revision 2")).to_be_visible()
        peer.get_by_label("Title", exact=True).fill("Stale")
        button(peer, "Preview times").click()
        button(peer, "Save draft").click()
        expect(peer.get_by_role("alert")).to_contain_text("another tab")

        expect(peer.get_by_role("alert")).to_be_focused()
        expect(button(peer, "Save draft")).to_have_count(0)
        expect(peer.get_by_label("Unsaved title")).to_have_value("Stale")
        assert peer.evaluate("document.documentElement.scrollWidth <= innerWidth")
        with peer.expect_popup() as opened:
            peer.get_by_role("link", name="Open current schedule in a new tab").press("Enter")
        current = opened.value
        expect(current.get_by_label("Title", exact=True)).to_have_value("Monday recap")
        expect(current.get_by_text("Paused · Revision 2")).to_be_visible()
        current.close()
        expect(peer.get_by_label("Unsaved title")).to_have_value("Stale")

        # A transport failure must stay visible outside the chat composer.
        held = []
        tab.route("**/api/session", lambda route: held.append(route), times=1)
        button(tab, "Sign out").click()
        expect(button(tab, "Signing out…")).to_be_disabled()
        assert len(held) == 1 and held[0].request.method == "DELETE"
        held[0].fulfill(status=503, body="internal fixture detail")
        warning = tab.get_by_role("alert")
        expect(warning).to_contain_text("You may still be signed in")
        expect(tab.locator("body")).not_to_contain_text("internal fixture detail")
        assert tab.request.get(site.origin + "/api/threads").status == 200
        expect(peer.get_by_role("alert")).to_contain_text("another tab")
        tab.set_viewport_size({"width": 390, "height": 844})
        expect(warning).to_be_in_viewport()
        button(tab, "Conversations").tap()
        expect(tab.locator("aside").get_by_role("alert")).to_be_in_viewport()
        button(tab, "Sign out").tap()
        expect(tab.get_by_label("Pairing code")).to_be_visible()
        expect(peer.get_by_label("Pairing code")).to_be_visible()
        assert tab.request.get(site.origin + "/api/threads").status == 401
        tab.set_viewport_size({"width": 1280, "height": 850})
        peer.close()

        site.request("/api/session")
        site.request("/api/session", 204, "POST", {"code": site.code()})
        assert json.loads(site.request(api + "/save", 200, "POST", request))["id"] == draft_link.split("/")[-1]
        endpoint = api + "/" + draft_link.split("/")[-1]
        # An old editor omitting the catch-up field must never replace a saved zero.
        legacy = {k: v for k, v in request["draft"].items() if k != "catchUp"}
        site.request(api + "/save", 400, "POST", {**request, "draft": legacy, "version": 3, "id": draft_link.split("/")[-1]})
        assert json.loads(site.request(endpoint + "/history/0"))["draft"]["catchUp"] == 0
        for action in ("run", "resume", "activate"):
            site.request(endpoint + "/" + action, 400, "POST", {"operation": request["operation"], "version": 3})
        site.request(endpoint + "/sample/run", 404, "POST", {})
        site.request(endpoint + "/script/approve", 404, "POST", {})
        site.request(api + "/runs", 403, "POST", {}, xsrf=False)
        site.request(api + "/runs", 400, "POST", {"owner": "foreign"})
        site.request(api + "/preview", 400, "POST", {**request["draft"], "catchUp": 1441})
        site.request(api + "/save", 403, "POST", request, xsrf=False)
        site.request(api + "/save", 400, "POST", {**request, "owner": "wrong"})
        site.request(api + "/save", 400, "POST", {**request, "draft": {**request["draft"], "agent": "Assistant"}})
        site.request(api + "/" + draft_link.split("/")[-1] + "/runs/" + run_link.split("/")[-1], 404)
        readonly = "/api" + run_link[len(site.origin):].split("/runs/")[0]
        before = json.loads(site.request(readonly + "/history/0"))
        assert not before["available"] and before["state"] == "Planning"
        for action in ("pause", "archive"):
            site.request(readonly + "/" + action, 409, "POST",
                         {"operation": request["operation"], "version": before["version"]})
        assert json.loads(site.request(readonly + "/history/0")) == before
        proof = json.loads(site.request("/api" + run_link[len(site.origin):]))
        assert proof["effectHold"] and proof["status"] == "TimedOut"
        assert "sample" not in json.dumps(proof) and "input" not in proof
        site.request("/ws/" + proof["thread"], 404, upgrade=True)
        assert not json.loads(site.request("/api/threads"))
        site.request(api + "/save", 401, "POST", request,
                     before_body=lambda: site.request("/api/session", 204, "DELETE"))
    with site.running():
        tab.set_viewport_size({"width": 390, "height": 844})
        tab.clock.install()
        tab.goto(run_link)
        pair(tab, site)
        expect(tab.get_by_text(hold)).to_be_visible()
        assert tab.evaluate("document.documentElement.scrollWidth <= innerWidth")
        button(tab, "Conversations").tap()
        button(tab, "Schedules").tap()
        tab.get_by_text("Monday recap").first.tap()
        expect(tab.get_by_label("Title", exact=True)).to_have_value("Monday recap")
        expect(tab.locator(".times div")).to_have_count(5)
        assert tab.evaluate("document.documentElement.scrollWidth <= innerWidth")
        button(tab, "Archive").tap()
        button(tab, "Confirm archive").tap()
        expect(tab.get_by_text("Archived · Revision 2")).to_be_visible()
        expect(tab.get_by_text("Draft edited", exact=False).first).to_be_visible()
        # Advance the local privacy timer without waiting eight hours. Server
        # revocation while binding a request is covered independently above.
        await_expiry = tab.get_by_label("Pairing code")
        tab.clock.fast_forward(8 * 60 * 60 * 1000 + 1000)
        expect(await_expiry).to_be_visible()
        expect(tab.locator("af-schedules")).to_have_count(0)
        with sqlite3.connect(site.data / "agentfletch.db") as db:
            assert db.execute("SELECT count(*) FROM Runs").fetchone() == (1,)
            assert db.execute("SELECT count(*) FROM ToolInvocations").fetchone() == (1,)
            assert db.execute("SELECT count(*) FROM Schedules").fetchone() == (3,)
    assert not errors
    context.close()


def transition(tab, time, local, utc, change):
    button(tab, "＋ New schedule").click()
    tab.get_by_label("Time zone").select_option("America/New_York")
    tab.get_by_label("Local time").fill(time)
    button(tab, "Preview times").click()
    rows = tab.locator(".times div")
    expect(rows).to_have_count(5)
    for part in (local, utc, change):
        expect(rows.first).to_contain_text(part)
    assert tab.evaluate("document.documentElement.scrollWidth <= innerWidth")
    button(tab, "← All schedules").click()


def rehearse(site, fixture, browser):
    context = browser.new_context(ignore_https_errors=True, viewport={"width": 1280, "height": 850}, has_touch=True, timezone_id="Asia/Tokyo")
    tab = context.new_page()
    result = "Sample briefing · Library opens at 9 am."
    with site.running(fixture, lab=True):
        tab.goto(site.origin)
        pair(tab, site)
        button(tab, "Schedules").click()
        transition(tab, "02:30", "2027-03-14 03:00 -04:00", "07:00 UTC", "Clock change · Requested 2027-03-14 02:30")
        tab.get_by_text("Synthetic briefing").first.click()
        button(tab, "Resume rehearsal").click()
        link = tab.url
        with tab.expect_response("**/sample/run") as response:
            button(tab, "Run sample").click()
        assert response.value.status == 204
        expect(tab.get_by_text(result)).to_be_visible()
        first = tab.get_by_role("link", name="View run").get_attribute("href")
        endpoint = "/api" + link[len(site.origin):] + "/sample/"
        def post(action, body):
            return tab.evaluate("""async ([url, body]) => (await fetch(url, {
                method:'POST', headers:{'Content-Type':'application/json',
                'X-XSRF-TOKEN':document.cookie.split('__Host-XSRF-TOKEN=')[1].split(';')[0]},
                body:JSON.stringify(body)})).status""", [endpoint + action, body])
        assert post("run", response.value.request.post_data_json) == 409
        with tab.expect_response("**/sample/hold") as held:
            button(tab, "Hold sample").click()
        expect(button(tab, "Cancel sample")).to_be_visible()
        tab.set_viewport_size({"width": 390, "height": 844})
        tab.reload()
        button(tab, "Pause rehearsal").tap()
        expect(button(tab, "Resume rehearsal")).to_be_visible()
        current = tab.evaluate("async url => (await (await fetch(url)).json()).version",
                               endpoint.removesuffix("sample/") + "history/0")
        assert post("cancel", {"operation": held.value.request.post_data_json["operation"],
                               "version": current, "run": first.split("/")[-1]}) == 409
        button(tab, "Cancel sample").tap()
        expect(tab.get_by_text("Run admitted · Cancelled", exact=False)).to_be_visible()
        assert tab.evaluate("document.documentElement.scrollWidth <= innerWidth")
    with site.running(fixture, lab="fold"):
        tab.goto(link)
        pair(tab, site)
        expect(tab.get_by_text(result)).to_be_visible()
        expect(tab.get_by_text("Run admitted · Cancelled", exact=False)).to_be_visible()
        expect(tab.get_by_role("link", name="View run")).to_have_count(2)
        button(tab, "← All schedules").tap()
        transition(tab, "01:30", "2027-11-07 01:30 -04:00", "05:30 UTC", "Earlier occurrence only")
        tab.get_by_text("Synthetic briefing").first.tap()
        button(tab, "Find runs").tap()
        expect(tab.get_by_text("Run history", exact=True)).to_be_visible()
        tab.get_by_label("Outcome on this page").select_option("Completed")
        expect(tab.get_by_role("link", name="View run")).to_have_attribute("href", first)
        assert tab.evaluate("document.documentElement.scrollWidth <= innerWidth")
        tab.get_by_role("link", name="View run").tap()
        expect(tab.get_by_text("Completed", exact=True)).to_be_visible()
        with sqlite3.connect(site.data / "agentfletch.db") as db:
            assert db.execute("SELECT count(*) FROM Runs").fetchone() == (2,)
            assert db.execute("SELECT count(*) FROM ToolInvocations").fetchone() == (0,)
    context.close()


if __name__ == "__main__":
    if not __debug__:
        raise SystemExit("Assertions required")
    with TemporaryDirectory() as folder, sync_playwright() as playwright:
        browser = playwright.chromium.launch(executable_path=os.environ.get("CHROMIUM") or shutil.which("chromium"))
        verify(Site(Path(sys.argv[1]), folder), Path(sys.argv[2]).resolve(), browser)
        with TemporaryDirectory() as data:
            drafts(Site(Path(sys.argv[1]), data), Path(sys.argv[2]).resolve(), browser)
        with TemporaryDirectory() as data:
            planner(Site(Path(sys.argv[1]), data), browser)
        with TemporaryDirectory() as data:
            cloud_planner(Site(Path(sys.argv[1]), data), Path(sys.argv[2]).resolve(), browser)
        for approved in (False, True):
            with TemporaryDirectory() as data:
                interrupted_planner(Site(Path(sys.argv[1]), data), Path(sys.argv[2]).resolve(), browser, approved)
        with TemporaryDirectory() as lab:
            rehearse(Site(Path(sys.argv[1]), lab), Path(sys.argv[2]).resolve(), browser)
        with TemporaryDirectory() as data:
            catchup(Site(Path(sys.argv[1]), data), Path(sys.argv[2]).resolve(), browser)
        print("PASS schedules", browser.version)
        browser.close()
