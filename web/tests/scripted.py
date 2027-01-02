"""Opt-in local application with genuine one-shot Quartz triggers and scripted registrations only."""
import os
from datetime import datetime, timezone, timedelta
from pathlib import Path
import shutil
import sqlite3
import sys
from tempfile import TemporaryDirectory
import time

from playwright.sync_api import expect, sync_playwright
from browser import button, pair
from published import Site


def create(tab, title, agent, instruction, minutes, anchor=None):
    button(tab, "＋ New schedule").click()
    tab.get_by_label("Title", exact=True).fill(title)
    tab.get_by_label("Assigned agent").select_option(agent)
    tab.get_by_label("Instructions").fill(instruction)
    tab.get_by_role("combobox", name="Repeat", exact=True).select_option("elapsed")
    if agent == "Echo":
        tab.get_by_label("First time (UTC)").fill((anchor or datetime.now(timezone.utc) + timedelta(seconds=75)).strftime("%Y-%m-%dT%H:%M"))
        tab.get_by_label("Every (minutes)").fill("5")
    else:
        # Keep cancellation-only schedules away from a daily trigger.
        tab.get_by_label("First time (UTC)").fill("2099-01-01T00:00")
    button(tab, "Preview times").click()
    button(tab, "Save draft").click()
    expect(tab.get_by_text("Paused · Revision 1")).to_be_visible()
    expect(button(tab, "Enable schedule")).to_have_count(0)
    tab.get_by_label("Grant minutes").fill(str(minutes))
    button(tab, "Grant scripted access").click()
    expect(button(tab, "Enable schedule")).to_be_visible()
    return tab.url


def await_outcome(tab, status):
    # Admission and cancellation acknowledge before settlement. Only repeat reads.
    outcome = tab.get_by_text("Run admitted · " + status, exact=False).first
    deadline = time.monotonic() + 10
    while not outcome.is_visible() and time.monotonic() < deadline:
        button(tab, "Refresh status").click()
        tab.wait_for_timeout(100)
    expect(outcome).to_be_visible()


def exercise(site, browser):
    context = browser.new_context(ignore_https_errors=True, viewport={"width": 1280, "height": 850}, has_touch=True)
    tab = context.new_page()
    with site.observed("Library opens at nine.", "synthetic briefing", schedules="Echo,Outline") as logs:
        tab.goto(site.origin)
        pair(tab, site)
        button(tab, "Schedules").click()
        expiry = create(tab, "Short grant", "Outline", "Summarize this synthetic briefing. " * 6, 1)
        button(tab, "Enable schedule").click()
        button(tab, "Run now").click()
        expect(button(tab, "Cancel this run")).to_be_visible()
        button(tab, "Pause schedule").click()
        expect(button(tab, "Enable schedule")).to_be_visible()
        tab.get_by_label("Instructions").fill("Unsent while cancelling")
        button(tab, "Preview times").click()
        expect(button(tab, "Save draft")).to_be_enabled()
        button(tab, "Cancel this run").click()
        expect(tab.get_by_role("region", name="Next five")).to_have_count(0)
        expect(tab.get_by_label("Instructions")).to_have_value("Unsent while cancelling")
        tab.reload()
        await_outcome(tab, "Cancelled")
        button(tab, "← All schedules").click()
        recurring = create(tab, "Minute sample", "Echo", "Library opens at nine.", 30)
        button(tab, "Enable schedule").click()
        with tab.expect_response("**/script/run") as sent:
            button(tab, "Run now").click()
        assert sent.value.ok
        assert tab.evaluate("""async ([url, body]) => (await fetch(url, {
            method:'POST', headers:{'Content-Type':'application/json',
            'X-XSRF-TOKEN':document.cookie.split('__Host-XSRF-TOKEN=')[1].split(';')[0]},
            body:JSON.stringify(body)})).status""",
            [sent.value.url, sent.value.request.post_data_json]) == 409
        await_outcome(tab, "Completed")
        button(tab, "Sign out").click()
        expect(tab.get_by_label("Pairing code")).to_be_visible()
        # Observe the committed timer admission while there is no browser session.
        with sqlite3.connect(site.data / "agentfletch.db") as db:
            def count():
                return db.execute("""SELECT count(*) FROM ScheduleChanges c JOIN Occurrences o
                    ON c.AdmittedOccurrence=o.Id JOIN Runs r ON c.RunId=r.Id
                    WHERE r.EndedUtc IS NOT NULL AND o.Slot NOT LIKE 'manual/%'""").fetchone()[0]
            initial = count()
            until = time.monotonic() + 90
            while count() == initial and time.monotonic() < until:
                time.sleep(.2)
            assert count() == initial + 1
        with sqlite3.connect(site.data / "timers.sqlite") as clock:
            assert clock.execute("SELECT count(*) FROM QRTZ_TRIGGERS WHERE NEXT_FIRE_TIME > 0").fetchone() == (1,)
    with sqlite3.connect(site.data / "agentfletch.db") as db:
        expected = db.execute("""SELECT lower(Schedule),lower(AdmittedOccurrence),lower(RunId)
                               FROM ScheduleChanges WHERE AdmittedOccurrence IS NOT NULL""").fetchall()
    assert set(expected) == {(e["ScheduleId"], e["OccurrenceId"], e["RunId"])
                             for kind, e in logs if kind == 1004 and e["Outcome"] == "settled"}
    assert any(kind == 1001 and e["Status"] == "Cancelled" for kind, e in logs)
    with site.running(schedules="Echo,Outline"):
        tab.set_viewport_size({"width": 390, "height": 844})
        tab.goto(recurring)
        pair(tab, site)
        expect(tab.get_by_text("Granted until", exact=False)).to_be_visible()
        expect(tab.get_by_text("Run admitted · Completed", exact=False)).to_have_count(initial + 2)
        expect(tab.get_by_text(f"{initial+2} of 3 runs reserved", exact=False)).to_be_visible()
        peer = context.new_page()
        peer.goto(recurring)
        expect(button(peer, "Run now")).to_be_visible()
        tab.set_viewport_size({"width": 320, "height": 760})
        button(tab, "Pause schedule").tap()
        tab.get_by_label("Instructions").fill("Reviewed local revision")
        button(tab, "Revoke grant").tap()
        expect(button(tab, "Grant scripted access")).to_be_disabled()
        expect(tab.get_by_label("Instructions")).to_have_value("Reviewed local revision")
        expect(button(tab, "Save draft")).to_be_disabled()
        button(tab, "Preview times").tap()
        button(tab, "Save draft").tap()
        expect(tab.get_by_text("Paused · Revision 2")).to_be_visible()
        button(peer, "Run now").click()
        expect(peer.get_by_role("alert")).to_contain_text("another tab")
        peer.close()
        assert tab.evaluate("document.documentElement.scrollWidth <= innerWidth")
        tab.goto(expiry)
        # The one-minute grant may still have time left if the timer arrived early.
        until = time.monotonic() + 65
        while not tab.get_by_text("Expired", exact=False).count() and time.monotonic() < until:
            button(tab, "Refresh status").click()
            tab.wait_for_timeout(500)
        expect(tab.get_by_text("Expired", exact=False)).to_be_visible()
        expect(button(tab, "Enable schedule")).to_have_count(0)
        tab.get_by_label("Instructions").fill("Keep this local copy")

        # Another owner tab commits between revocation and the history GET.
        peer = context.new_page()
        def compete(route):
            peer.goto(expiry)
            peer.get_by_label("Instructions").fill("Saved in other tab")
            button(peer, "Preview times").click()
            button(peer, "Save draft").click()
            expect(peer.get_by_text("Paused · Revision 2")).to_be_visible()
            button(peer, "Grant scripted access").click()
            button(peer, "Enable schedule").click()
            expect(button(peer, "Run now")).to_be_enabled()
            route.continue_()
        tab.route("**/history/0", compete, times=1)
        button(tab, "Revoke grant").tap()
        copy = tab.get_by_label("Unsaved instructions")
        expect(copy).to_have_value("Keep this local copy", timeout=10000)
        expect(copy).not_to_be_editable()
        copy.focus()
        expect(copy).to_be_focused()
        assert tab.evaluate("document.documentElement.scrollWidth <= innerWidth")
        expect(button(tab, "Save draft")).to_have_count(0)
        expect(button(tab, "Run now")).to_be_disabled()
        button(tab, "Revoke grant").tap()
        expect(button(tab, "Revoke grant")).to_have_count(0)
        expect(copy).to_have_value("Keep this local copy")
        peer.close()
    with site.running(schedules="Echo,Outline"):
        tab.goto(expiry)
        pair(tab, site)
        expect(tab.get_by_label("Instructions")).to_have_value("Saved in other tab")
        tab.goto(recurring)
        expect(tab.get_by_label("Instructions")).to_have_value("Reviewed local revision")
        expect(button(tab, "Grant scripted access")).to_be_visible()
        with sqlite3.connect(site.data / "agentfletch.db") as db:
            assert db.execute("SELECT count(*) FROM Runs").fetchone() == (initial + 3,)
            assert db.execute("SELECT count(*) FROM Runs WHERE EndedUtc IS NULL OR EndedUtc < StartedUtc").fetchone() == (0,)
            assert db.execute("SELECT count(*) FROM ToolInvocations").fetchone() == (0,)
    context.close()


def catchup(site, fixture, browser):
    context = browser.new_context(ignore_https_errors=True, viewport={"width": 1280, "height": 850}, has_touch=True)
    tab = context.new_page()
    anchor = (datetime.now(timezone.utc) + timedelta(minutes=3)).replace(second=0, microsecond=0)
    previous, latest = "Morning doors open at nine.", "Morning doors open at ten."
    links = tab.get_by_role("link", name="View run")

    def settled(count):
        with sqlite3.connect(site.data / "agentfletch.db") as db:
            until = time.monotonic() + 10
            while db.execute("SELECT count(EndedUtc) FROM Runs").fetchone()[0] < count:
                assert time.monotonic() < until
                time.sleep(.05)
            rows = db.execute("""SELECT lower(r.ThreadId),lower(c.AdmittedOccurrence),lower(r.Id)
                FROM Runs r JOIN ScheduleChanges c ON r.Id=c.RunId ORDER BY r.Position""").fetchall()
            assert len(rows) == count
            return rows

    with site.running(schedules="Echo"):
        tab.goto(site.origin)
        pair(tab, site)
        button(tab, "Schedules").click()
        link = create(tab, "Morning notice", "Echo", previous, 30, anchor)
        button(tab, "Enable schedule").click()
        button(tab, "Run now").click()
        await_outcome(tab, "Completed")
        first, = settled(1)
        button(tab, "Pause schedule").click()
        tab.get_by_label("Instructions").fill(latest)
        button(tab, "Preview times").click()
        button(tab, "Save draft").click()
        expect(tab.get_by_text("Paused · Revision 2")).to_be_visible()
        expect(button(tab, "Enable schedule")).to_have_count(0)
        button(tab, "Grant scripted access").click()
        button(tab, "Enable schedule").click()
        expect(button(tab, "Pause schedule")).to_be_visible()
        button(tab, "← All schedules").click()
        expired = create(tab, "Short grant", "Echo", "Do not replay.", 1, anchor)
        button(tab, "Enable schedule").click()
        expect(button(tab, "Pause schedule")).to_be_visible()

    # Three five-minute slots pass during synthetic downtime. Only the last is due.
    with site.running(fixture, lab="catchup"):
        saved = settled(2)
        old, new = saved
        assert old == first and old[0] == new[0] and old[1] != new[1] and old[2] != new[2]
        tab.set_viewport_size({"width": 320, "height": 760})
        tab.goto(link)
        pair(tab, site)
        expect(links).to_have_count(2)
        expect(tab.get_by_text("up to but excluding", exact=False)).to_be_visible()
        history = tab.evaluate("async () => (await (await fetch('/api'+location.pathname+'/history/0')).json()).history")
        admitted, advance = history[:2]
        due = anchor + timedelta(minutes=10)
        assert datetime.fromisoformat(advance["misses"]["from"]) == anchor
        assert datetime.fromisoformat(advance["misses"]["until"]) == due and not advance["misses"]["includeEnd"]
        assert datetime.fromisoformat(admitted["slots"][0]["resolved"]) == due
        assert admitted["runId"] == new[2] and admitted["briefing"].endswith(latest)
        assert tab.evaluate("document.documentElement.scrollWidth <= innerWidth")
        for index, (row, message) in enumerate([(new, latest), (old, previous)]):
            links.nth(index).tap()
            result = tab.get_by_role("region", name="Saved result")
            expect(result).to_contain_text(message)
            for value in row:
                expect(tab.get_by_text(value, exact=True)).to_be_visible()
            expect(tab.get_by_text("20 min", exact=True)).to_be_visible()
            expect(tab.get_by_text("2 min", exact=True)).to_be_visible()
            assert tab.evaluate("document.documentElement.scrollWidth <= innerWidth")
            button(tab, "← Morning notice · History").tap()
        tab.goto(expired)
        expect(tab.get_by_text("Expired", exact=False)).to_be_visible()
        expect(tab.get_by_text("through", exact=False)).to_be_visible()
        expect(links).to_have_count(0)
        expect(button(tab, "Run now")).to_have_count(0)
        button(tab, "Revoke grant").tap()
        expect(button(tab, "Grant scripted access")).to_be_visible()

    with site.running(fixture, lab="catchup"):
        tab.goto(link)
        pair(tab, site)
        expect(links).to_have_count(2)
        button(tab, "Revoke grant").tap()
        expect(button(tab, "Grant scripted access")).to_be_visible()
        assert settled(2) == saved
    with site.running():
        tab.goto(link + "/runs/" + new[2])
        pair(tab, site)
        expect(tab.get_by_text(new[2], exact=True)).to_be_visible()
        expect(tab.get_by_role("region", name="Saved result")).to_have_count(0)
        assert tab.evaluate("async () => (await (await fetch('/api'+location.pathname)).json()).briefing === null")
    context.close()


def interrupted(site, browser):
    context = browser.new_context(ignore_https_errors=True)
    tab = context.new_page()
    with site.running(schedules="Echo,Outline"):
        tab.goto(site.origin)
        pair(tab, site)
        button(tab, "Schedules").click()
        link = create(tab, "Interrupted sample", "Outline", "Review the synthetic bulletin. " * 6, 30)
        button(tab, "Enable schedule").click()
        button(tab, "Run now").click()
        expect(button(tab, "Cancel this run")).to_be_visible()
        site.crash()
    with site.running(schedules="Echo,Outline"):
        tab.goto(link)
        pair(tab, site)
        expect(tab.get_by_text("Recovery review required", exact=False).first).to_be_visible()
        expect(button(tab, "Cancel this run")).to_have_count(0)
        expect(button(tab, "Run now")).to_have_count(0)
        expect(button(tab, "Enable schedule")).to_have_count(0)
        button(tab, "Revoke grant").click()
        expect(button(tab, "Revoke grant")).to_have_count(0)
        expect(button(tab, "Grant scripted access")).to_have_count(0)
        tab.get_by_role("link", name="View run").click()
        expect(tab.get_by_text("Recovery review required", exact=True)).to_be_visible()
        with sqlite3.connect(site.data / "agentfletch.db") as db:
            assert db.execute("SELECT count(*), count(EndedUtc) FROM Runs").fetchone() == (1, 0)
    with site.running(schedules="Echo"):
        tab.goto(link)
        pair(tab, site)
        expect(tab.get_by_text("Recovery review required", exact=False).first).to_be_visible()
        button(tab, "← All schedules").click()
        button(tab, "＋ New schedule").click()
        expect(tab.get_by_label("Assigned agent")).to_have_value("Echo")
        expect(tab.get_by_label("Assigned agent").locator("option")).to_have_count(1)
    context.close()


if __name__ == "__main__":
    if not __debug__:
        raise SystemExit("Assertions required")
    with TemporaryDirectory() as folder, sync_playwright() as playwright:
        browser = playwright.chromium.launch(executable_path=os.environ.get("CHROMIUM") or shutil.which("chromium"))
        exercise(Site(Path(sys.argv[1]), folder), browser)
        with TemporaryDirectory() as crash:
            interrupted(Site(Path(sys.argv[1]), crash), browser)
        print("PASS scripted schedule", browser.version)
        browser.close()
