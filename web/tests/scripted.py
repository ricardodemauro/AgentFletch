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


def create(tab, title, agent, instruction, minutes):
    button(tab, "＋ New schedule").click()
    tab.get_by_label("Title", exact=True).fill(title)
    tab.get_by_label("Assigned agent").select_option(agent)
    tab.get_by_label("Instructions").fill(instruction)
    tab.get_by_role("combobox", name="Repeat", exact=True).select_option("elapsed")
    if agent == "Echo":
        tab.get_by_label("First time (UTC)").fill((datetime.now(timezone.utc) + timedelta(seconds=75)).strftime("%Y-%m-%dT%H:%M"))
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
        button(tab, "Cancel this run").click()
        button(tab, "Refresh status").click()
        expect(tab.get_by_text("Run admitted · Cancelled", exact=False)).to_be_visible()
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
        button(tab, "Refresh status").click()
        expect(tab.get_by_text("Run admitted · Completed", exact=False).first).to_be_visible()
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
        button(tab, "Revoke grant").tap()
        expect(button(tab, "Grant scripted access")).to_be_visible()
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
    with site.running(schedules="Echo,Outline"):
        tab.goto(recurring)
        pair(tab, site)
        expect(button(tab, "Grant scripted access")).to_be_visible()
        with sqlite3.connect(site.data / "agentfletch.db") as db:
            assert db.execute("SELECT count(*) FROM Runs").fetchone() == (initial + 3,)
            assert db.execute("SELECT count(*) FROM Runs WHERE EndedUtc IS NULL OR EndedUtc < StartedUtc").fetchone() == (0,)
            assert db.execute("SELECT count(*) FROM ToolInvocations").fetchone() == (0,)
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
