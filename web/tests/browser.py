"""Run against a clean publish directory with the existing Chromium/Playwright tools."""
import json
import os
from pathlib import Path
import shutil
import sys
from tempfile import TemporaryDirectory

from playwright.sync_api import expect, sync_playwright
from published import Site

NOTES = ("Review the workshop plan\nCheck the presentation equipment\n"
         "Print a welcome card for each guest\nSet up the room for Friday")
TIMEOUT = 20000


def button(tab, name):
    return tab.get_by_role("button", name=name, exact=True)


def editor(tab):
    return tab.get_by_role("textbox", name="Message", exact=True)


def state(tab, name):
    expect(tab.get_by_role("status")).to_have_text(name, timeout=TIMEOUT)


def pair(tab, site):
    field = tab.get_by_label("Pairing code")
    field.fill(site.code())
    field.press("Enter")


def queue(tab):
    return tab.get_by_role("region", name="Pending messages").get_by_role("listitem")


def start(tab):
    editor(tab).fill(NOTES)
    editor(tab).press("Enter")
    state(tab, "Working")
    expect(tab.locator("article.stream")).to_be_visible()


def enqueue(tab, text, action):
    editor(tab).fill(text)
    tab.get_by_role("button", name=action).click()
    expect(queue(tab).filter(has_text=text)).to_be_visible()


def verify(site, browser):
    # New browser storage, disposable loopback certificate and mock-only host.
    context = browser.new_context(ignore_https_errors=True, viewport={"width": 1380, "height": 900})
    desktop = context.new_page()
    mobile = context.new_page()
    mobile.set_viewport_size({"width": 390, "height": 844})
    errors = []
    events = []
    for tab in [desktop, mobile]:
        tab.on("pageerror", lambda error: errors.append(error.name))
    desktop.on("websocket", lambda ws: ws.on("framereceived", lambda frame: events.append(json.loads(frame))))

    # Drop one acknowledgement at the receiving tab only. All requests and all
    # other frames travel over the real WSS connection. Never inject a reply.
    mobile.add_init_script("""
      window.WebSocket = class extends WebSocket {
        set onmessage(handler) {
          window.testSocket = this;
          super.onmessage = e => {
            const frame = JSON.parse(e.data);
            if (window.dropFollowUp && frame.type === 'response' && frame.command === 'follow_up') {
              window.dropped = true;
              return;
            }
            handler(e);
          };
        }
      };
    """)
    with site.running():
        desktop.goto(site.origin)
        pair(desktop, site)
        state(desktop, "Ready")
        desktop.get_by_label("Agent").select_option("Outline")
        start(desktop)
        link = desktop.url
        mobile.goto(link)
        state(mobile, "Working")
        enqueue(mobile, "Send a recap", "Follow up")
        enqueue(desktop, "Check seating", "Steer")
        expect(queue(mobile)).to_have_count(2)
        state(desktop, "Ready")
        state(mobile, "Ready")
        assert sum(e.get("assistantMessageEvent", {}).get("type") == "text_delta" for e in events) > 1
        # Steering is a turn in the first run. Follow-up starts only after agent_end.
        lifecycle = [e["type"] for e in events if e["type"] in
                     ("agent_start", "turn_start", "agent_end", "agent_settled")]
        assert lifecycle == ["agent_start", "turn_start", "turn_start", "agent_end",
                             "agent_start", "turn_start", "agent_end", "agent_settled"], lifecycle
        users = desktop.locator("article.user")
        expect(users).to_have_text([NOTES, "Check seating", "Send a recap"])

        # Have the other tab witness acceptance before losing the sender socket.
        start(desktop)
        state(mobile, "Working")
        mobile.evaluate("window.dropFollowUp = true")
        editor(mobile).fill("Keep this pending")
        mobile.get_by_role("button", name="Follow up").click()
        mobile.wait_for_function("window.dropped === true")
        expect(queue(desktop)).to_have_count(1)
        mobile.evaluate("window.testSocket.close()")
        button(desktop, "Stop").click()
        state(desktop, "Paused")
        state(mobile, "Disconnected")
        expect(editor(mobile)).to_have_value("Keep this pending")

        # Hold the real GET until the warning has been checked. No fabricated state.
        held = []
        mobile.route("**/queue", lambda route: held.append(route))
        with mobile.expect_request("**/queue"):
            button(mobile, "Reconnect").click()
        state(mobile, "Paused")
        expect(button(mobile, "Checking…")).to_be_disabled()
        assert len(held) == 1
        held[0].continue_()
        expect(queue(mobile)).to_have_count(1)
        mobile.unroute("**/queue")
        expect(editor(mobile)).to_have_value("Keep this pending")
        expect(button(mobile, "I’ve checked")).to_be_enabled()
        mobile.reload()
        state(mobile, "Paused")
        expect(editor(mobile)).to_have_value("")
        button(mobile, "I’ve checked").click()
        enqueue_count = len([e for e in events if e["type"] == "agent_start"])
        assert enqueue_count == 3
        expect(queue(mobile)).to_have_count(1)
        assert mobile.evaluate("document.documentElement.scrollWidth <= innerWidth")

    # A new process must not resume automatically or accept the previous cookie.
    with site.running():
        mobile.goto(link)
        pair(mobile, site)
        state(mobile, "Paused")
        desktop.goto(link)
        state(desktop, "Paused")
        expect(queue(desktop)).to_have_count(1)
        button(mobile, "Resume queue").click()
        state(desktop, "Working")
        state(desktop, "Ready")
        expect(users).to_have_text([NOTES, "Check seating", "Send a recap", NOTES, "Keep this pending"])
        start(desktop)
        state(mobile, "Working")
        enqueue(mobile, "Discard this", "Follow up")
        button(mobile, "Stop").click()
        state(desktop, "Paused")
        button(desktop, "Clear queue").click()
        state(mobile, "Ready")
        desktop.reload()
        state(desktop, "Ready")
        expect(users).to_have_count(6)
        expect(desktop.get_by_role("log")).not_to_contain_text("Discard this")
        editor(mobile).fill("Unsent notes")
        mobile.evaluate("window.testSocket.close()")
        state(mobile, "Disconnected")
        button(mobile, "Reconnect").click()
        state(mobile, "Ready")
        expect(editor(mobile)).to_have_value("Unsent notes")
        expect(mobile.locator("article.user")).to_have_count(6)
        button(desktop, "Sign out").click()
        expect(mobile.get_by_label("Pairing code")).to_be_visible()
        mobile.reload()
        expect(mobile.get_by_label("Pairing code")).to_be_visible()
        expect(mobile.get_by_role("log")).to_have_count(0)
        assert not errors, errors
    context.close()


if __name__ == "__main__":
    binary = os.environ.get("CHROMIUM") or shutil.which("chromium") or shutil.which("google-chrome")
    if not binary or not __debug__:
        sys.exit("Use normal Python and point CHROMIUM to an installed browser.")
    with TemporaryDirectory() as folder, sync_playwright() as playwright:
        client = playwright.chromium.launch(executable_path=binary)
        try:
            verify(Site(Path(sys.argv[1]), folder), client)
            print("PASS Chromium", client.version, "desktop + mobile, Pi queue, restart, reconnect and sign-out")
        finally:
            client.close()
