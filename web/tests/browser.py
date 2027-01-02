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


def verify_fences(tab, reply):
    tab.context.grant_permissions(["clipboard-read", "clipboard-write"])
    diagram = """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 480 196">
<title>Weekly builds completed, Monday through Friday</title>
<defs><linearGradient id="jade"><stop offset="0%" stop-color="#238670"/>
<stop offset="100%" stop-color="#0d6557"/></linearGradient></defs>
<path d="M24 148 L456 148" stroke="#b7cfc7"/>
<g>""" + "".join(
        f'<rect x="{x-25}" y="{148-v*4}" width="50" height="{v*4}" rx="5" fill="url(#jade)"/>'
        f'<text x="{x}" y="{137-v*4}" text-anchor="middle" fill="#184b46">{v}</text>'
        f'<text x="{x}" y="174" text-anchor="middle" font-size="14" fill="#465663">{day}</text>'
        for x, v, day in zip(range(64, 425, 88), [12, 18, 15, 22, 26], ["Mon", "Tue", "Wed", "Thu", "Fri"])
    ) + "</g></svg>"
    code = "const builds = [12, 18, 15, 22, 26];\nconst total = builds.reduce((sum, n) => sum + n, 0);"

    def send(source):
        count = reply.count()
        editor(tab).fill(source)
        editor(tab).press("Enter")
        expect(reply).to_have_count(count + 1, timeout=TIMEOUT)
        state(tab, "Ready")
        return reply.last

    panel = send("## Weekly builds\n\n**93 builds** completed this week. Friday led with 26.\n\n"
                 f"```svg\n{diagram}\n```\n\n### Calculate the total\n\n```ts\n{code}\n```")
    image = panel.get_by_role("img", name="Weekly builds completed, Monday through Friday")
    expect(image).to_be_visible()
    assert image.evaluate("c => c.getContext('2d').getImageData(160,300,1,1).data[3]") == 255
    expect(panel.locator('[data-tone=keyword]').first).to_have_text("const")
    for width in (1280, 390, 320):
        tab.set_viewport_size({"width": width, "height": 840})
        assert panel.evaluate("e => e.scrollWidth <= e.clientWidth && document.documentElement.scrollWidth <= innerWidth")
        if width == 320:
            assert panel.locator("pre").evaluate("p => p.scrollWidth > p.clientWidth")
    button(panel, "Show source").press("Enter")
    expect(panel.locator("pre")).to_have_count(2)
    for index, expected in enumerate((diagram, code)):
        assert panel.locator("pre").nth(index).text_content() == expected
        panel.get_by_role("button", name="Copy source").nth(index).click()
        tab.wait_for_function("async text => await navigator.clipboard.readText() === text", arg=expected)
    tab.evaluate("window.chatSocket.close()")
    state(tab, "Disconnected")
    button(tab, "Reconnect").click()
    state(tab, "Ready")
    expect(image).to_be_visible()
    tab.reload()
    state(tab, "Ready")
    expect(image).to_be_visible()
    expect(panel.locator("pre")).to_have_count(1)
    snippets = {"cs": "public class Box {}", "py": "def count(): return 1", "js": "let x = 1;",
                "json": '{"ok":true}', "sql": "SELECT 1", "sh": "echo hello",
                "html": "<script>alert(1)</script>", "css": "a { color: red }",
                "yml": "key: true", "xml": '<node id="x"/>'}
    sample = send("\n".join(f"```{lang}\n{text}\n```" for lang, text in snippets.items()))
    for i, expected in enumerate(snippets.values()):
        block = sample.locator("pre").nth(i)
        expect(block.locator("span:not([data-tone=''])").first).to_be_visible()
        assert block.text_content() == expected
    expect(sample.locator("script,node")).to_have_count(0)
    sample = send('```html"><img src=https://example.org/x>\n</code><script>bad()</script>\n```\n```svg\n' + diagram)
    expect(sample.locator("canvas,img,script,[data-tone]")).to_have_count(0)
    expect(sample).to_contain_text("Close the SVG fence")
    for first, second in [
        ('<script>alert(1)</script>', '<g onload="alert(1)"/>'),
        ('<foreignObject><iframe src="https://example.org"/></foreignObject>', '<animate/>'),
        ('<g><image href="https://example.org"/></g>', '<style>@import "https://example.org";</style>'),
        ('<text style="fill:red">x</text>', '<circle r="3" fill="url(https://example.org)"/>'),
        ('<a href="javascript:bad()"/>', '<defs><linearGradient id="x" href="//example.org"/></defs>'),
        ('<path d="M0 0L"/>', '<rect width="50000" height="10"/>'),
        ('<g>'*9 + '</g>'*9, '<g/>'*129),
        ('</svg><html>', '<text>&amp;</text>'),
        ('<!DOCTYPE svg SYSTEM "https://example.org">', '<use href="#x"/>'),
    ]:
        bad = send("\n".join(f'```svg\n<svg viewBox="0 0 10 10"><circle r="4"/>{bad}</svg>\n```'
                             for bad in (first, second)))
        expect(bad.locator(".code-note")).to_have_count(2)
        expect(bad.locator("canvas,img,object,iframe,svg,script,a")).to_have_count(0)
    expect(send("```svg\n" + "界"*2800 + "\n```")).to_contain_text("8 KiB")
    pair_of_charts = f"```svg\n{diagram}\n```\n"*2
    for _ in range(3):
        send(pair_of_charts)
    for restart in (False, True):
        if restart:
            tab.reload()
            state(tab, "Ready")
        expect(reply.locator("canvas")).to_have_count(6)
        expect(reply.last.locator("pre")).to_have_count(2)
        assert reply.last.locator("pre").first.text_content() == diagram
        reply.first.scroll_into_view_if_needed()
        reply.last.scroll_into_view_if_needed()
        expect(reply.locator("canvas")).to_have_count(6)


def verify_markdown(site, browser):
    context = browser.new_context(ignore_https_errors=True, has_touch=True, viewport={"width": 1280, "height": 900})
    tab = context.new_page()
    errors = []
    external = []
    # Fragment only the received Echo delta. Preserve its exact text and hold
    # following frames until the test has observed each incomplete boundary.
    tab.add_init_script("""
      window.WebSocket = class extends WebSocket {
        set onmessage(handler) {
          window.chatSocket = this;
          const held = [];
          window.advance = () => held.shift()();
          super.onmessage = event => {
            const frame = JSON.parse(event.data);
            if (held.length) return held.push(() => handler(event));
            const part = frame.assistantMessageEvent;
            if (part?.type !== 'text_delta' || !part.delta.startsWith('## Trip plan')) return handler(event);
            const text = part.delta;
            const cuts = [0, text.indexOf(':---') + 2, text.indexOf('[Docs]') + 12, text.length];
            for (let i = 1; i < cuts.length; ++i) {
              held.push(() => {
                part.delta = text.slice(cuts[i - 1], cuts[i]);
                handler(new MessageEvent('message', {data: JSON.stringify(frame)}));
              });
            }
            held.push(() => { while (held.length) window.advance(); });
            window.advance();
          };
        }
      };
    """)
    tab.on("pageerror", lambda error: errors.append(error.name))
    tab.route("**/*", lambda r: r.continue_() if r.request.url.startswith(site.origin + "/")
              else (external.append(r.request.resource_type), r.abort()))
    with site.running():
        tab.goto(site.origin)
        pair(tab, site)
        state(tab, "Ready")
        # Actual fragmented Outline stream. The label is inert until message_end.
        editor(tab).fill("[Docs](https://example.org) **Ready** <img src=x onerror=alert(1)> " + "word " * 700)
        editor(tab).press("Enter")
        stream = tab.locator("article.stream")
        expect(stream.locator("strong")).to_have_text("Ready")
        expect(stream.locator("a,img")).to_have_count(0)
        state(tab, "Ready")
        expect(tab.locator("article ol a")).to_have_text("Docs")
        tab.locator("aside .primary").click()
        tab.get_by_label("Agent", exact=True).select_option("Echo")
        source = r"""## Trip plan

```svg
<svg viewBox="0 0 10 10"><circle r="4"/></svg>
```

> *Note* and ~~old~~ `code`

- Pack
  - Socks

| Departure station and platform | Destination station and platform | Transfer duration | Fare |
| :--- | :---: | ---: | ---: |
| North \| Gate | South | 15 minutes | **$20** |

[Docs](https://example.org/guide) ![diagram](https://example.org/pixel)
[js](JaVaScRiPt:alert(1)) [data](data:text/html,test) [relative](/path)
[auth](https://name:pass@example.org) [slash](https://example.org\@evil.invalid)
[http](http://example.org) [entity](javascript&#58;alert) [network](//example.org)

<script>window.injected=true</script>

<svg onload="window.injected=true"></svg>

[malformed](https://example.org/%GG) [encoded](%6aavascript:alert)

<img src="https://example.org/image" onerror="window.injected=true">

```text
""" + "column " * 60  # Intentionally unclosed.
        editor(tab).fill(source)
        editor(tab).press("Enter")
        expect(stream).to_contain_text("Departure station")
        expect(stream.locator("table,canvas")).to_have_count(0)
        log = tab.get_by_role("main", name="Conversation history")
        tab.wait_for_function("document.querySelector('main').scrollTop > 50")
        log.evaluate("el => el.scrollTop = 10")
        latest = button(tab, "Latest reply")
        expect(latest).to_be_in_viewport()
        tab.evaluate("window.advance()")
        expect(stream.locator("table")).to_have_count(1)
        tab.evaluate("window.advance()")
        expect(stream.locator("pre")).to_be_visible()
        assert log.evaluate("el => el.scrollTop") == 10
        expect(stream.locator("a,script,img,svg[onload]")).to_have_count(0)
        tab.evaluate("window.advance()")
        reply = tab.locator("article:not(.stream) af-markdown")
        expect(reply.get_by_role("heading", level=2)).to_have_text("Trip plan")
        state(tab, "Ready")
        expect(tab.locator("article.user")).to_have_text(source)
        assert log.evaluate("el => el.scrollTop") == 10
        latest.focus()
        latest.press("Enter")
        expect(reply.locator("..")).to_be_focused()
        expect(reply.get_by_role("heading", name="Trip plan")).to_be_in_viewport()
        expect(tab.locator("article.user table,article.user a")).to_have_count(0)
        expect(reply.locator("blockquote em")).to_have_text("Note")
        expect(reply.locator("blockquote code")).to_have_text("code")
        expect(reply.locator("ul ul li")).to_have_text("Socks")
        expect(reply.locator("th[scope=col]")).to_have_count(4)
        expect(reply.locator("td").first).to_have_text("North | Gate")
        expect(reply.locator("td").last).to_have_css("text-align", "right")
        expect(reply.locator("a")).to_have_count(1)
        expect(reply.locator("a")).to_have_attribute("href", "https://example.org/guide")
        expect(reply.locator("a")).to_have_attribute("rel", "noopener noreferrer")
        expect(reply).to_contain_text("diagram")
        expect(reply).to_contain_text("<script>")
        before = reply.inner_text()
        tab.evaluate("window.chatSocket.close()")
        state(tab, "Disconnected")
        button(tab, "Reconnect").click()
        state(tab, "Ready")
        expect(reply).to_have_count(1)
        assert reply.inner_text() == before
        tab.reload()
        state(tab, "Ready")
        expect(reply.locator("table")).to_have_count(1)
        assert reply.inner_text() == before
        expect(reply.locator("script,img,iframe,svg,object,[onerror]")).to_have_count(0)
        assert not tab.evaluate("!!window.injected")
        for width in (1280, 390, 320):
            tab.set_viewport_size({"width": width, "height": 844})
            assert tab.evaluate("document.documentElement.scrollWidth <= innerWidth && document.querySelector('main').scrollWidth <= document.querySelector('main').clientWidth")
            for name in ("Scrollable table", "Code block"):
                region = reply.get_by_role("region", name=name)
                region.focus()
                expect(region).to_be_focused()
                if width < 400:
                    assert region.evaluate("el => { el.scrollLeft = 60; return el.scrollLeft > 0; }")
            expect(editor(tab)).to_be_in_viewport()
        verify_fences(tab, reply)
        overflow = "**unparsed** " + "|" * 3800
        editor(tab).fill(overflow)
        editor(tab).press("Enter")
        expect(reply.last.locator(".literal")).to_have_text(overflow)
        state(tab, "Ready")
        assert not errors and not external
    context.close()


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
              return;
            }
            handler(e);
          };
        }
      };
    """)
    with site.observed("Check seating", "Send a recap") as logs:
        desktop.goto(site.origin)
        pair(desktop, site)
        state(desktop, "Ready")
        # The longest agent option sets the intrinsic width even before selection.
        desktop.set_viewport_size({"width": 320, "height": 568})
        desktop.get_by_label("Agent", exact=True).select_option("Background workshop")
        expect(button(desktop, "New background check")).to_be_visible()
        assert desktop.evaluate("document.documentElement.scrollWidth <= 320")
        expect(desktop.get_by_role("status")).to_be_in_viewport(ratio=1)
        menu = button(desktop, "Conversations")
        desktop.emulate_media(reduced_motion="reduce")
        menu.press("Enter")
        expect(desktop.locator("aside .primary")).to_be_focused()
        assert desktop.locator("aside").evaluate("el => el.getAnimations({subtree:true}).length === 0")
        assert desktop.locator("aside .primary").evaluate("el => getComputedStyle(el).outlineStyle !== 'none'")
        desktop.keyboard.press("Escape")
        expect(menu).to_be_focused()
        desktop.emulate_media(reduced_motion="no-preference")
        desktop.set_viewport_size({"width": 1380, "height": 900})
        desktop.get_by_label("Agent", exact=True).select_option("Outline")
        start(desktop)
        link = desktop.url
        with mobile.expect_websocket() as connection:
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
        with connection.value.expect_event(
            "framereceived", predicate=lambda frame: json.loads(frame).get("command") == "follow_up"
        ):
            mobile.get_by_role("button", name="Follow up").click()
        expect(queue(desktop)).to_have_count(1)
        mobile.evaluate("window.testSocket.close()")
        button(desktop, "Stop").click()
        state(desktop, "Paused")
        state(mobile, "Disconnected")
        expect(editor(mobile)).to_have_value("Keep this pending")
        cancelled = desktop.get_by_role("alert").filter(has_text="Last run cancelled")
        expect(cancelled).to_be_visible()
        expect(desktop.locator("article.stream")).to_have_count(0)

        # Hold the real GET until the warning has been checked. No fabricated state.
        held = []
        mobile.route("**/queue", lambda route: held.append(route))
        with mobile.expect_request("**/queue"):
            button(mobile, "Reconnect").click()
        state(mobile, "Paused")
        expect(button(mobile, "Checking…")).to_be_disabled()
        expect(mobile.get_by_text("Last run cancelled", exact=False)).to_have_count(0)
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
    assert any(kind == 1001 and event["Status"] == "Cancelled" for kind, event in logs)
    assert any(kind == 1002 and event["InputTokens"] is None for kind, event in logs)
    with site.running():
        mobile.goto(link)
        pair(mobile, site)
        state(mobile, "Paused")
        desktop.goto(link)
        state(desktop, "Paused")
        expect(queue(desktop)).to_have_count(1)
        expect(cancelled).to_be_visible()
        expect(mobile.get_by_text("Last run cancelled", exact=False)).to_be_visible()
        button(mobile, "Resume queue").click()
        state(desktop, "Working")
        state(desktop, "Ready")
        expect(users).to_have_text([NOTES, "Check seating", "Send a recap", NOTES, "Keep this pending"])
        expect(cancelled).to_have_count(0)
        assert snapshot(desktop)["status"] == "Completed"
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
        # Confirmed sign-out must reach a tab without WSS even when the
        # initiating chat sees the closed socket and the DELETE reply is lost.
        idle = context.new_page()
        idle.goto(site.origin + "/schedules")
        expect(button(idle, "Run history")).to_be_visible()
        held = []
        desktop.route("**/api/session", lambda route: held.append((route, route.fetch())), times=1)
        button(desktop, "Sign out").click()
        expect(desktop.get_by_label("Pairing code")).to_be_visible()
        (route, response), = held
        assert route.request.method == "DELETE" and response.status == 204
        route.abort()
        expect(idle.get_by_label("Pairing code")).to_be_visible()
        expect(mobile.get_by_label("Pairing code")).to_be_visible()
        mobile.reload()
        expect(mobile.get_by_label("Pairing code")).to_be_visible()
        expect(mobile.get_by_role("log")).to_have_count(0)
        assert not errors, errors
    context.close()


def snapshot(tab):
    return tab.evaluate("""async () => {
      const response = await fetch('/api/threads/' + location.pathname.split('/')[2] + '/queue');
      if (!response.ok) throw Error('Cannot inspect this thread');
      return response.json();
    }""")


def recover_status(tab, observed):
    return tab.evaluate("""async snapshot => {
      const xsrf = document.cookie.split('; ').find(x => x.startsWith('__Host-XSRF-TOKEN=')).split('=')[1];
      const response = await fetch('/api/threads/' + location.pathname.split('/')[2] + '/recover', {
        method: 'POST', headers: {'Content-Type': 'application/json', 'X-XSRF-TOKEN': xsrf},
        body: JSON.stringify({snapshot})
      });
      return response.status;
    }""", observed["snapshot"])


def verify_recovery(site, browser):
    context = browser.new_context(ignore_https_errors=True, viewport={"width": 1280, "height": 840})
    tab = context.new_page()
    tab.add_init_script("""
      window.WebSocket = class extends WebSocket {
        // Delay just the outgoing state request until a real delta has
        // arrived after history. Preserve the ordering of all server frames.
        send(data) {
          if (window.delayState && JSON.parse(data).type === 'get_state') {
            this.held = data;
            return;
          }
          super.send(data);
        }
        set onmessage(handler) {
          window.testSocket = this;
          super.onmessage = event => {
            const frame = JSON.parse(event.data);
            if (window.dropPrompt && frame.type === 'response' && frame.command === 'prompt') return;
            handler(event);
            if (frame.command === 'get_messages') this.historyRead = true;
            if (this.held && this.historyRead && frame.type === 'message_update' &&
                frame.assistantMessageEvent.type === 'text_delta') {
              window.delayState = false;
              super.send(this.held);
              this.held = null;
            }
          };
        }
      };
    """)
    replies = tab.locator("article:not(.user):not(.stream)")
    users = tab.locator("article.user")
    with site.running():
        tab.goto(site.origin)
        pair(tab, site)
        state(tab, "Ready")
        start(tab)
        link = tab.url
        live = snapshot(tab)
        assert live["status"] == "Running" and not live["needsRecovery"]
        assert recover_status(tab, live) == 409
        editor(tab).fill("Local draft")
        tab.evaluate("window.delayState = true; window.testSocket.close()")
        state(tab, "Disconnected")
        button(tab, "Reconnect").click()
        state(tab, "Working")
        expect(tab.get_by_text("Reconnected during a reply", exact=False)).to_be_visible()
        assert tab.evaluate("window.delayState === false")
        expect(tab.locator("article.stream")).to_have_count(0)
        state(tab, "Ready")
        expect(editor(tab)).to_have_value("Local draft")
        expect(replies).to_have_count(1)
        expect(replies.locator("ol > li")).to_have_text(NOTES.splitlines())
        completed = snapshot(tab)
        assert completed["runId"] == live["runId"] and completed["status"] == "Completed"

        # Lose just the response on an otherwise healthy socket. The action was
        # accepted. Expiration must force verification instead of replaying it.
        tab.evaluate("window.dropPrompt = true")
        editor(tab).fill("One copy")
        editor(tab).press("Enter")
        expect(replies).to_have_count(2)
        state(tab, "Disconnected")
        button(tab, "Reconnect").click()
        state(tab, "Ready")
        expect(editor(tab)).to_have_value("One copy")
        expect(button(tab, "Send")).to_be_disabled()
        button(tab, "I’ve checked").click()
        expect(users).to_have_count(2)
        tab.evaluate("window.dropPrompt = false")
        start(tab)
        before_queue = snapshot(tab)
        enqueue(tab, "Process only after resume", "Follow up")
        orphan = snapshot(tab)
        assert before_queue["snapshot"] != orphan["snapshot"]
        assert orphan["status"] == "Running"
        site.crash()
        state(tab, "Disconnected")

    with site.running():
        tab.goto(link)
        pair(tab, site)
        state(tab, "Recovery")
        expect(replies).to_have_count(2)
        expect(users).to_have_count(3)
        expect(queue(tab)).to_have_text(["Follow-upProcess only after resume"])
        assert snapshot(tab) == {**orphan, "needsRecovery": True}
        assert recover_status(tab, before_queue) == 409
        if sys.platform == "linux":
            import fcntl
            lease = site.data / ("agentfletch-" + orphan["runId"].replace("-", "") + ".lease")
            with lease.open("r+b") as handle:
                fcntl.flock(handle, fcntl.LOCK_EX | fcntl.LOCK_NB)
                assert recover_status(tab, orphan) == 409
        peer = context.new_page()
        peer.set_viewport_size({"width": 390, "height": 844})
        peer.goto(link)
        state(peer, "Recovery")
        expect(button(peer, "Resume queue")).to_have_count(0)
        expect(button(peer, "Send")).to_have_count(0)
        assert peer.evaluate("document.documentElement.scrollWidth <= innerWidth")

        # A third reader holds an old HTTP response. A fourth misses the
        # notification and only sends its queue request after recovery.
        late = context.new_page()
        missed = context.new_page()
        missed.add_init_script('window.BroadcastChannel = class extends BroadcastChannel { constructor(n) { super(n); this.close(); } }')
        waiting = []
        for reader in (late, missed):
            reader.route("**/queue", lambda route: waiting.append(route), times=1)
            with reader.expect_request("**/queue"):
                reader.goto(link)
            state(reader, "Connecting")
        assert len(waiting) == 2
        stale = waiting[0].fetch()
        assert stale.json()["needsRecovery"]

        # Both owner tabs submit the same observed snapshot. Release both requests
        # after admission in the UI, before either has received an HTTP response.
        held = []
        for page in (tab, peer):
            page.route("**/recover", lambda route: held.append(route))
            with page.expect_request("**/recover"):
                button(page, "Mark interrupted").click()
        assert len(held) == 2
        with tab.expect_response("**/recover") as first, peer.expect_response("**/recover") as second:
            for route in held:
                route.continue_()
        assert sorted([first.value.status, second.value.status]) == [204, 409]
        state(late, "Paused")
        waiting[0].fulfill(response=stale)
        waiting[1].continue_()
        state(missed, "Paused")
        for page in (tab, peer, late, missed):
            page.unroute("**/recover")
            state(page, "Paused")
            expect(page.get_by_text("Run interrupted.", exact=False)).to_be_visible()
            observed = snapshot(page)
            assert observed["status"] == "Interrupted" and observed["runId"] == orphan["runId"]
            assert observed["followUp"] == orphan["followUp"] and not observed["needsRecovery"]
        assert recover_status(tab, orphan) == 409
        expect(users).to_have_count(3)
        expect(replies).to_have_count(2)
        button(tab, "Resume queue").click()
        state(peer, "Working")
        state(tab, "Ready")
        tab.reload()
        state(tab, "Ready")
        expect(users).to_have_text([NOTES, "One copy", NOTES, "Process only after resume"])
        expect(replies).to_have_count(3)
        expect(replies.last.locator("ol > li")).to_have_text(["Process only after resume"])
        final = snapshot(tab)
        assert final["status"] == "Completed" and final["runId"] != orphan["runId"]
        assert not final["followUp"]
        # Revoke an open socket before a new prompt, then verify the saved run is unchanged.
        marker = site.data / (link.split("/")[-1] + ".thread")
        binding = marker.read_bytes()
        marker.unlink()
        editor(tab).fill("Must never run")
        editor(tab).press("Enter")
        expect(tab.get_by_role("alert").filter(has_text="unavailable")).to_be_visible()
        expect(users).to_have_count(0)
        expect(replies).to_have_count(0)
        assert recover_status(peer, orphan) == 404
        peer.reload()
        expect(peer.get_by_role("alert")).to_contain_text("unavailable")
        expect(peer.locator("article")).to_have_count(0)
        marker.write_bytes(binding)
        assert snapshot(peer) == final
    context.close()


def verify_handoff(site, browser):
    import sqlite3

    context = browser.new_context(ignore_https_errors=True, viewport={"width": 1380, "height": 900})
    tab, phone = context.new_page(), context.new_page()
    phone.set_viewport_size({"width": 390, "height": 844})
    tasks = "Book studio @Mia\nCheck projector\nPrint badges @Jo"
    result = "2 of 3 tasks have an owner. Add an @owner to line 2."
    field = tab.get_by_label("Task list")
    with site.running():
        tab.goto(site.origin)
        pair(tab, site)
        state(tab, "Ready")
        tab.get_by_label("Agent", exact=True).select_option("Task review")
        button(tab, "Start task review").click()
        state(tab, "Lead · Ready")
        link = tab.url
        thread = link.split("/")[-1]
        endpoint = "/api/threads/" + thread + "/review"

        def read(page):
            response = page.request.get(site.origin + endpoint)
            assert response.ok
            view = response.json()
            assert set(view) == {"recovery", "steps", "phase", "owner", "snapshot", "queued", "canQueue"}
            return view

        before = read(tab)
        field.fill(tasks)
        button(tab, "Review tasks").click()
        state(tab, "Lead · Working")
        phone.goto(link)
        stale = phone.evaluate("""async ([url, snapshot]) => (await fetch(url + '/prompt', {
          method: 'POST', headers: {'Content-Type':'application/json',
            'X-XSRF-TOKEN': document.cookie.split('__Host-XSRF-TOKEN=')[1].split(';')[0]},
          body: JSON.stringify({snapshot, message:'Never admitted'})
        })).status""", [endpoint, before["snapshot"]])
        assert stale == 409
        state(tab, "Reviewer · Working")
        tab.reload()
        for page in (tab, phone):
            state(page, "Lead · Ready")
            expect(page.get_by_text(result, exact=True)).to_have_count(1)
            assert page.evaluate("document.documentElement.scrollWidth <= innerWidth")
        settled = read(tab)
        assert settled["steps"] == [
            {"owner": "Lead", "status": "Passed to Reviewer", "request": tasks, "result": None},
            {"owner": "Reviewer", "status": "Returned to Lead", "request": None, "result": None},
            {"owner": "Lead", "status": "Completed", "request": None, "result": result}]
        assert read(phone) == settled

        field.fill("Original task")
        button(tab, "Review tasks").click()
        expect(button(tab, "Queue for Lead")).to_be_visible()
        field.fill("Set up chairs @Jo")
        button(tab, "Queue for Lead").click()
        state(tab, "Lead · Paused")
        paused = read(tab)
        assert paused["queued"] == "Set up chairs @Jo"
        assert paused["steps"][3:] == [
            {"owner": "Lead", "status": "Failed", "request": "Original task", "result": None}]
        button(tab, "Run queued review").click()
        state(tab, "Lead · Working")
        tab.reload()
        state(tab, "Lead · Ready")
        final = read(tab)
        assert final["queued"] is None and final["steps"][:4] == paused["steps"]
        assert len(final["steps"]) == 7 and final["steps"][4]["request"] == paused["queued"]
        assert final["steps"][-1]["result"] == "The task has an owner."
    with site.running():
        phone.goto(link)
        pair(phone, site)
        state(phone, "Lead · Ready")
        current = read(phone)
        assert current["snapshot"] != final["snapshot"] and current == {**final, "snapshot": current["snapshot"]}
        assert workshop_submit(phone, "review", "prompt", {"snapshot": final["snapshot"], "message": "stale"}) == 409
        with sqlite3.connect(f"file:{site.data}/agentfletch.db?mode=ro", uri=True) as db:
            assert db.execute("SELECT COUNT(*) FROM Runs").fetchone() == (7,)
            assert db.execute("SELECT COUNT(*) FROM ToolInvocations").fetchone() == (5,)
            assert db.execute("""SELECT COUNT(*) FROM Handoffs h JOIN ToolInvocations t
                ON h.RunId=t.RunId AND h.CallId=t.CallId""").fetchone() == (4,)
        phone.get_by_label("Task list").fill("Interrupted review")
        button(phone, "Review tasks").click()
        state(phone, "Reviewer · Working")
        site.crash()
    with site.running():
        phone.goto(link)
        pair(phone, site)
        state(phone, "Reviewer · Blocked")
        assert read(phone)["steps"][:-2] == final["steps"]
        observed = read(phone)
        if sys.platform == "linux":
            import fcntl
            with sqlite3.connect(f"file:{site.data}/agentfletch.db?mode=ro", uri=True) as db:
                active, = db.execute("SELECT ActiveRunId FROM Threads WHERE Id=?", (thread.upper(),)).fetchone()
            lease = site.data / ("agentfletch-" + active.lower().replace("-", "") + ".lease")
            with lease.open("r+b") as handle:
                fcntl.flock(handle, fcntl.LOCK_EX | fcntl.LOCK_NB)
                assert workshop_submit(phone, "review", "interrupt", {"snapshot": observed["snapshot"]}) == 409
                assert read(phone) == observed
        button(phone, "Mark interrupted").click()
        expect(phone.locator(".stage").last).to_contain_text("Interrupted")
        assert read(phone)["steps"][-1]["status"] == "Interrupted"
        assert workshop_submit(phone, "review", "interrupt", {"snapshot": observed["snapshot"]}) == 409
        expect(button(phone, "Review tasks")).to_have_count(0)
        (site.data / (thread + ".thread")).unlink()
        expect(phone.get_by_role("alert")).to_contain_text("unavailable", timeout=TIMEOUT)
        expect(phone.get_by_text(result, exact=True)).to_have_count(0)
    context.close()


def workshop_view(site, page, path):
    endpoint = site.origin + "/api/threads/" + page.url.split("/")[-1] + "/" + path
    response = page.request.get(endpoint)
    assert response.ok
    value = response.json()
    assert set(value) == {"clearContinues", "recovery", "background", "taskId", "delivered", "phase", "steps", "snapshot", "status", "queued", "owner",
                          "canNote", "canQueue", "canAbort", "canCancel", "canDrain", "available"}
    assert all(set(step) == {"owner", "status", "request", "result"} for step in value["steps"])
    assert all(private not in response.text() for private in
               ["delegate_task", "detach_task", "ask_parent", "answer_child", "relevantContext", "How many spare packs?"])
    return value

def workshop_submit(tab, path, action, payload):
    return tab.evaluate("""async ([path, action, body]) => (await fetch('/api/threads/' +
      location.pathname.split('/').pop() + '/' + path + '/' + action, {
      method: 'POST', headers: {'Content-Type':'application/json',
        'X-XSRF-TOKEN': document.cookie.split('__Host-XSRF-TOKEN=')[1].split(';')[0]},
      body: JSON.stringify(body)
    })).status""", [path, action, payload])


def check_deliveries(site, logs, task):
    import sqlite3
    with sqlite3.connect(site.data / "agentfletch.db") as db:
        expected = db.execute("""SELECT lower(d.Delivery), lower(r.Run) FROM Deliveries d JOIN Receipts r
                              ON d.Delivery=r.Delivery AND d.Root=r.Root AND d.Destination=r.Destination WHERE d.Task=?""", (task.upper(),)).fetchall()
    assert len(expected) == 4
    assert set(expected) == {(e["DeliveryId"], e["RunId"]) for kind, e in logs
                             if kind == 1001 and e["TaskId"] == task and e["DeliveryId"]}
    assert any(kind == 1003 and e["Status"] == "Succeeded" and e["Dispatched"] for kind, e in logs)


def verify_linked(site, browser):
    import sqlite3

    context = browser.new_context(ignore_https_errors=True, viewport={"width": 1380, "height": 900})
    tab, phone = context.new_page(), context.new_page()
    phone.set_viewport_size({"width": 390, "height": 844})
    report = "Prepare 18 packs for 16 attendees, including 2 spares."

    def launch(available=False):
        tab.get_by_label("Agent", exact=True).select_option("Workshop planner")
        button(tab, "Start workshop").click()
        tab.get_by_label("Attendees").fill("16")
        if available:
            tab.get_by_role("checkbox").check()
        button(tab, "Calculate packs").click()
        expect(tab.locator(".supply")).to_contain_text("Running", timeout=TIMEOUT)
        return tab.url

    def view(page):
        return workshop_view(site, page, "plan")

    def submit(action, payload):
        return workshop_submit(tab, "plan", action, payload)

    def db():
        return sqlite3.connect(f"file:{site.data}/agentfletch.db?mode=ro", uri=True)

    with site.observed(report, "Check chairs") as logs:
        tab.goto(site.origin)
        pair(tab, site)
        state(tab, "Ready")
        link = launch()
        initial = view(tab)
        assert not initial["available"] and not initial["canNote"]
        assert submit("note", {"snapshot": initial["snapshot"], "message": "Denied"}) == 409
        phone.goto(link)
        expect(phone.locator(".supply")).to_contain_text("Running")
        tab.reload()
        for page in [tab, phone]:
            expect(page.get_by_text(report, exact=True)).to_be_visible(timeout=TIMEOUT)
            expect(page.get_by_text(report, exact=True)).to_have_count(1)
            assert page.evaluate("document.documentElement.scrollWidth <= innerWidth")
        final = view(tab)
        assert final == view(phone) and final["taskId"] == initial["taskId"]
        assert [step["status"] for step in final["steps"]] == [
            "Assigned to Supplies", "Asked Planner about spare packs", "Answered Supplies", "Confirmed pack count"]
        with db() as check:
            root, task, child = check.execute("SELECT Root, Task, ChildThread FROM Tasks").fetchone()
            assert root.lower() == link.split("/")[-1] and task.lower() == final["taskId"] and child != root
            assert check.execute("""SELECT COUNT(*) FROM Questions q JOIN Answers a
                ON q.Question=a.Question AND q.Task=a.Task JOIN Receipts p ON p.Delivery=a.QuestionDelivery
                JOIN Receipts c ON c.Delivery=a.AnswerDelivery WHERE q.Task=? AND p.Destination=?
                AND c.Destination=? AND p.Run=a.ParentRun""", (task, root, child)).fetchone() == (1,)
            assert check.execute("SELECT COUNT(*), COUNT(DISTINCT Run) FROM Receipts").fetchone() == (4, 4)
            assert check.execute("SELECT COUNT(*) FROM Runs").fetchone() == (5,)
        # Even a forged catalog file must not turn a child into an owner root.
        marker = site.data / (child.lower() + ".thread")
        marker.write_text("linked:Planner")
        for suffix in ["/plan", "/queue", "/review"]:
            assert tab.request.get(site.origin + "/api/threads/" + child + suffix).status == 404
        assert len(tab.request.get(site.origin + "/api/threads").json()) == 1
        assert not tab.evaluate("""id => new Promise(resolve => {
            const ws = new WebSocket('wss://' + location.host + '/ws/' + id);
            ws.onopen = () => { ws.close(); resolve(true); };
            ws.onerror = () => resolve(false);
        })""", child)
        marker.unlink()

        button(tab, "＋ New chat").click()
        # Keep the interacting tab foregrounded. Background throttling can
        # shift a Stop click to a later, already claimed queue item.
        tab.bring_to_front()
        continued = launch(True)
        editor = tab.get_by_label("Workshop note")
        editor.fill("Projector by the door")
        button(tab, "Send note").click()
        expect(button(tab, "Queue note")).to_be_visible()
        assert view(tab)["status"] == "Running"
        editor.fill("Bring badges")
        button(tab, "Queue note").click()
        expect(tab.get_by_role("region", name="Queued for Planner")).to_contain_text("Bring badges")
        button(tab, "Stop Planner").click()
        state(tab, "Planner · Paused")
        tab.reload()
        state(tab, "Planner · Paused")
        assert view(tab)["queued"] == "Queued note: Bring badges"
        button(tab, "Resume Planner").click()
        expect(tab.get_by_text(report, exact=True)).to_be_visible(timeout=TIMEOUT)
        saved = view(tab)
        assert saved["available"] and not saved["queued"]
        assert [s["status"] for s in saved["steps"][1:3]] == ["Cancelled", "Completed"]
        assert sum(s["result"] == report for s in saved["steps"]) == 1

        button(tab, "＋ New chat").click()
        launch()
        active = view(tab)
        assert submit("cancel", {"snapshot": active["snapshot"], "taskId": saved["taskId"]}) == 409
        # Lose only the HTTP acknowledgement after the real cancellation.
        def drop_ack(route):
            assert route.fetch().status == 202
            route.abort()

        tab.route("**/plan/cancel", drop_ack, times=1)
        button(tab, "Cancel Supplies").click()
        expect(tab.get_by_role("alert")).to_contain_text("Delivery uncertain")
        state(tab, "Planner · Ready")
        assert view(tab)["status"] == "Cancelled"
        button(tab, "I’ve checked").click()
        assert submit("cancel", {"snapshot": active["snapshot"], "taskId": active["taskId"]}) == 409
        expect(tab.get_by_text(report, exact=True)).to_have_count(0)
        button(tab, "＋ New chat").click()
        interrupted = launch(True)
        editor.fill("Check chairs")
        button(tab, "Send note").click()
        expect(button(tab, "Queue note")).to_be_visible()
        editor.fill("Extra table")
        button(tab, "Queue note").click()
        expect(tab.get_by_role("region", name="Queued for Planner")).to_contain_text("Extra table")
        site.crash()
    check_deliveries(site, logs, initial["taskId"])
    with site.running():
        tab.goto(interrupted)
        pair(tab, site)
        state(tab, "Planner · Blocked")
        expect(tab.get_by_role("region", name="Queued for Planner")).to_contain_text("Extra table")
        expect(button(tab, "Resume Planner")).to_have_count(0)
        archived = view(tab)
        assert not any(value for key, value in archived.items() if key.startswith("can"))
        assert submit("abort", {"snapshot": archived["snapshot"]}) == 409
        payload = {"snapshot": archived["snapshot"], "taskId": archived["taskId"]}
        assert submit("interrupt", {**payload, "taskId": saved["taskId"]}) == 409
        phone.goto(interrupted)
        state(phone, "Planner · Blocked")
        waiting = []
        for page in (phone, tab):
            page.route("**/interrupt", lambda route: waiting.append(route), times=1)
            with page.expect_request("**/interrupt"):
                button(page, "Mark interrupted").click()
        assert len(waiting) == 2
        with tab.expect_response("**/interrupt") as first, phone.expect_response("**/interrupt") as second:
            for route in waiting:
                route.continue_()
        assert sorted([first.value.status, second.value.status]) == [204, 409]
        remaining = view(tab)
        assert remaining["recovery"]["detail"].startswith("Supplies")
        assert remaining["queued"] == archived["queued"]
        site.crash()
    with site.running():
        tab.goto(interrupted)
        pair(tab, site)
        state(tab, "Planner · Blocked")
        assert submit("interrupt", {"snapshot": remaining["snapshot"], "taskId": remaining["taskId"]}) == 409
        button(tab, "Mark interrupted").click()
        button(tab, "Reopen workshop").click()
        state(tab, "Planner · Paused")
        expect(tab.get_by_role("region", name="Queued for Planner")).to_contain_text("Extra table")
        button(tab, "Resume Planner").click()
        state(tab, "Planner · Ready")
        recovered = view(tab)
        assert recovered["delivered"] and recovered["status"] == "Interrupted" and not recovered["queued"]
        assert sum(s["request"] == "Queued note: Extra table" for s in recovered["steps"]) == 1
        assert len(list(site.data.glob("*.recovery"))) == 2
        tab.goto(continued)
        state(tab, "Planner · Blocked")
        assert view(tab)["steps"] == saved["steps"]
        with db() as check:
            assert check.execute("SELECT COUNT(*) FROM Receipts WHERE Root=?", (root,)).fetchone() == (4,)
        (site.data / (continued.split("/")[-1] + ".thread")).unlink()
        expect(tab.get_by_role("alert")).to_contain_text("unavailable", timeout=TIMEOUT)
        expect(tab.get_by_text(report, exact=True)).to_have_count(0)
    context.close()


def verify_background(site, browser):
    import sqlite3
    import subprocess
    import uuid

    context = browser.new_context(ignore_https_errors=True, viewport={"width": 1380, "height": 900})
    tab, phone = context.new_page(), context.new_page()
    phone.set_viewport_size({"width": 390, "height": 844})
    tab.bring_to_front()
    report = "Prepare 26 packs for 24 attendees, including 2 spares."

    def launch(manual, *, switch=False):
        tab.get_by_label("Agent", exact=True).select_option("Background workshop")
        button(tab, "New background check").click()
        attendees = tab.get_by_label("Attendees")
        attendees.fill("24")
        questions = tab.get_by_label("Wake Organizer for questions")
        result = tab.get_by_label("Wake Organizer for the result")
        expect(questions).to_be_checked()
        expect(result).to_be_checked()
        if manual:
            tab.get_by_label("Wake Organizer for " + manual).uncheck()
        if switch:
            pending = tab.url
            tab.locator('nav button[aria-current="false"]').click()
            expect(tab.get_by_text(report, exact=True)).to_be_visible()
            tab.go_back()
            expect(tab).to_have_url(pending)
            expect(attendees).to_have_value("24")
            expect(questions).to_be_checked()
            expect(result).not_to_be_checked()
            expect(tab.get_by_text(report, exact=True)).to_have_count(0)
        button(tab, "Start background check").click()
        expect(tab.locator(".supply")).to_contain_text("Running", timeout=TIMEOUT)
        return tab.url

    def message(text):
        tab.get_by_label("Workshop note").fill(text)
        button(tab, "Send message").click()

    def receipts(root):
        with sqlite3.connect(f"file:{site.data}/agentfletch.db?mode=ro", uri=True) as db:
            row = db.execute("""SELECT Task, ChildThread FROM Tasks
                WHERE Root=? AND WorkerOwned=1 AND ParentThread=Root""", (root,)).fetchone()
            assert row and row[1] != root
            deliveries = db.execute("""SELECT d.Delivery, r.Run FROM Deliveries d JOIN Receipts r
                ON d.Delivery=r.Delivery AND d.Root=r.Root AND d.Destination=r.Destination
                JOIN Runs u ON u.Id=r.Run AND u.ThreadId=r.Destination
                WHERE d.Task=? AND d.Root=? ORDER BY d.Position""", (row[0], root)).fetchall()
            return row[0].lower(), row[1].lower(), deliveries

    def view():
        return workshop_view(site, tab, "background")

    def send(action, snapshot, task):
        return workshop_submit(tab, "background", action, {"snapshot": snapshot, "taskId": task})

    with site.observed(report, "When does check-in open?") as logs:
        tab.goto(site.origin)
        pair(tab, site)
        state(tab, "Ready")
        link = launch("questions")
        root = link.split("/")[-1].upper()
        wake = button(tab, "Wake Organizer")
        expect(wake).to_be_visible(timeout=TIMEOUT)
        pending = view()
        assert pending["background"]["wake"] == "question" and pending["canNote"]
        task = pending["taskId"]
        message("When does check-in open?")
        expect(tab.get_by_text("Check-in opens at 9 am.", exact=True)).to_be_visible(timeout=TIMEOUT)
        assert view()["status"] == "WaitingForParent"
        message("Review the room booking")
        expect(button(tab, "Stop Organizer")).to_be_enabled()
        old_turn = view()
        assert old_turn["canAbort"]
        button(tab, "Stop Organizer").click()
        state(tab, "Organizer · Paused")
        tab.reload()
        state(tab, "Organizer · Paused")
        assert view()["status"] == "WaitingForParent" and view()["steps"][-1]["status"] == "Cancelled"
        button(tab, "Resume Organizer").click()
        expect(wake).to_be_visible()
        observed = view()
        assert send("result", observed["snapshot"], task) == 409
        wake.click()
        expect(wake).to_have_count(0)
        assert send("question", observed["snapshot"], task) == 409
        # The worker now owns the question turn. A late Stop for the old
        # message must leave the answer and subsequent result intact.
        expect(tab.locator(".stage").filter(has_text="Asked Organizer")).to_be_visible()
        active = view()
        assert active["steps"][-1]["status"] == "Running" and not active["canAbort"]
        assert send("abort", old_turn["snapshot"], task) == 409
        assert send("abort", active["snapshot"], task) == 409
        tab.reload()
        phone.goto(link)
        for page in [tab, phone]:
            expect(page.get_by_text(report, exact=True)).to_be_visible(timeout=TIMEOUT)
            expect(page.get_by_text(report, exact=True)).to_have_count(1)
            assert page.evaluate("document.documentElement.scrollWidth <= innerWidth")
        final = view()
        assert final["delivered"] and final["taskId"] == task
        assert final == workshop_view(site, phone, "background")
        actual, child, records = receipts(root)
        assert actual == task and len(records) == len(set(run for _, run in records)) == 4
        assert sum(step["result"] == report for step in final["steps"]) == 1
        marker = site.data / (child + ".thread")
        marker.write_text("detached:Organizer")
        assert tab.request.get(site.origin + "/api/threads/" + child + "/background").status == 404
        assert tab.request.get(site.origin + "/api/threads/" + root + "/plan").status == 404
        assert len(tab.request.get(site.origin + "/api/threads").json()) == 1
        marker.unlink()

        tab.bring_to_front()
        button(tab, "＋ New chat").click()
        launch("the result", switch=True)
        expect(wake).to_be_visible(timeout=TIMEOUT)
        held = view()
        assert held["background"]["wake"] == "result" and not held["delivered"]
        expect(tab.get_by_text(report, exact=True)).to_have_count(0)
        assert send("result", held["snapshot"], task) == 409
        wake.click()
        expect(tab.get_by_text(report, exact=True)).to_be_visible(timeout=TIMEOUT)
        assert send("result", held["snapshot"], held["taskId"]) == 409

        button(tab, "＋ New chat").click()
        launch("questions")
        expect(wake).to_be_visible(timeout=TIMEOUT)
        live = view()
        assert send("cancel", live["snapshot"], task) == 409
        button(tab, "Cancel Supplies").click()
        state(tab, "Organizer · Ready")
        assert view()["status"] == "Cancelled" and view()["delivered"]
        assert send("question", live["snapshot"], live["taskId"]) == 409
        expect(tab.get_by_text(report, exact=True)).to_have_count(0)
        button(tab, "＋ New chat").click()
        deferred = launch("the result")
        expect(wake).to_be_visible(timeout=TIMEOUT)
        deferred_root = deferred.split("/")[-1].upper()
        pending_result = receipts(deferred_root)
        assert len(pending_result[2]) == 3
        button(tab, "＋ New chat").click()
        interrupted = launch(None)
        active_root = interrupted.split("/")[-1].upper()
        before = receipts(active_root)
        assert len(before[2]) == 1
        site.crash()
    # With the app stopped, use the existing test executable to commit an
    # uncertain effect. The published app never receives the probe tool.
    fixture = Path(__file__).resolve().parents[2] / "tests/AgentFletch.TaskFixture/bin/Debug/net10.0/AgentFletch.TaskFixture.dll"
    held_root = uuid.UUID(subprocess.check_output(
        ["dotnet", fixture, site.data, "web-hold"], text=True, timeout=40).strip())
    effects = (site.data / "effects").read_bytes()
    assert len(effects.splitlines()) == 1
    check_deliveries(site, logs, task)
    with site.running():
        tab.goto(interrupted)
        pair(tab, site)
        state(tab, "Organizer · Blocked")
        frozen = view()
        assert not any(value for key, value in frozen.items() if key.startswith("can"))
        assert send("cancel", frozen["snapshot"], frozen["taskId"]) == 409
        tab.goto(site.origin + "/t/" + str(held_root))
        state(tab, "Organizer · Blocked")
        expect(tab.get_by_role("alert")).to_contain_text("Unresolved effects")
        held = view()
        assert held["background"]["held"] and not held["delivered"]
        assert send("drain", held["snapshot"], held["taskId"]) == 409
        assert send("result", held["snapshot"], held["taskId"]) == 409
        tab.reload()
        state(tab, "Organizer · Blocked")
        assert view() == held and (site.data / "effects").read_bytes() == effects
        tab.goto(link)
        state(tab, "Organizer · Blocked")
        assert view()["steps"] == final["steps"]
        assert receipts(root) == (task, child, records) and receipts(active_root) == before
        button(tab, "Reopen workshop").click()
        state(tab, "Organizer · Ready")
        assert send("reopen", frozen["snapshot"], frozen["taskId"]) == 409
        (site.data / (root.lower() + ".thread")).unlink()
        expect(tab.get_by_role("alert")).to_contain_text("unavailable", timeout=TIMEOUT)
        expect(tab.get_by_text(report, exact=True)).to_have_count(0)
        tab.goto(interrupted)
        state(tab, "Organizer · Blocked")
        button(tab, "Mark interrupted").click()
        button(tab, "Reopen workshop").click()
        state(tab, "Organizer · Ready")
        assert view()["status"] == "Interrupted" and view()["delivered"]
        after = receipts(active_root)
        assert len(after[2]) == 2 and after[2][0] == before[2][0]
        tab.goto(deferred)
        state(tab, "Organizer · Blocked")
        button(tab, "Reopen workshop").click()
        expect(wake).to_be_visible()
        assert receipts(deferred_root) == pending_result
        wake.click()
        expect(tab.locator(".stage").last).to_contain_text("Running")
        claimed = receipts(deferred_root)
        assert len(claimed[2]) == 4
        site.crash()
    with site.running():
        tab.goto(interrupted)
        pair(tab, site)
        state(tab, "Organizer · Blocked")
        button(tab, "Reopen workshop").click()
        state(tab, "Organizer · Ready")
        assert receipts(active_root) == after
        tab.goto(deferred)
        state(tab, "Organizer · Blocked")
        expect(tab.get_by_role("alert")).to_contain_text("Result was claimed")
        button(tab, "Mark interrupted").click()
        expect(tab.get_by_role("alert")).to_contain_text("Result was consumed")
        spent = view()
        assert not spent["delivered"] and not spent["recovery"]["action"]
        assert send("reopen", spent["snapshot"], spent["taskId"]) == 409
        assert receipts(deferred_root) == claimed
        tab.goto(site.origin + "/t/" + str(held_root))
        expect(tab.get_by_role("alert")).to_contain_text("Unresolved effects")
        assert send("reopen", view()["snapshot"], held["taskId"]) == 409
        assert (site.data / "effects").read_bytes() == effects
    context.close()



def verify_reservations(site, browser):
    import subprocess
    import uuid
    import selectors

    site.data.mkdir(mode=0o700)
    fixture = Path(__file__).resolve().parents[2] / "tests/AgentFletch.TaskFixture/bin/Debug/net10.0/AgentFletch.TaskFixture.dll"

    def crash_at(action, barrier):
        with subprocess.Popen(["dotnet", fixture, site.data, action], stdin=subprocess.PIPE,
                              stdout=subprocess.PIPE, bufsize=0) as owner:
            try:
                with selectors.DefaultSelector() as ready:
                    ready.register(owner.stdout, selectors.EVENT_READ)
                    assert ready.select(20)
                    root = uuid.UUID(owner.stdout.readline().decode().strip())
                    assert ready.select(20) and owner.stdout.readline().decode().strip() == barrier
            finally:
                owner.kill()
        return site.origin + "/t/" + str(root)

    review = crash_at("web-reserved", "reserved")
    plan = crash_at("web-ready", "reserved")
    queued = crash_at("web-queued", "queued")
    held = [(crash_at("web-review-effect", "executing"), "review"),
            (crash_at("web-linked-effect", "executing"), "plan")]
    effects = (site.data / "effects").read_bytes()
    assert len(effects.splitlines()) == 2
    context = browser.new_context(ignore_https_errors=True, viewport={"width": 390, "height": 844})
    tab = context.new_page()
    for attempt in range(2):
        with site.running():
            tab.goto(review)
            pair(tab, site)
            if not attempt:
                state(tab, "Reviewer · Blocked")
                button(tab, "Resume handoff").click()
            state(tab, "Lead · Ready")
            expect(tab.get_by_text("The task has an owner.", exact=True)).to_have_count(1)
            tab.goto(plan)
            state(tab, "Planner · Blocked")
            if not attempt:
                expect(tab.get_by_role("alert")).to_contain_text("Start")
            button(tab, "Reopen workshop").click()
            state(tab, "Planner · Ready")
            expect(tab.get_by_text("Prepare 14 packs for 12 attendees, including 2 spares.", exact=True)).to_have_count(1)
            if not attempt:
                tab.goto(queued)
                state(tab, "Planner · Blocked")
                button(tab, "Reopen workshop").click()
                state(tab, "Planner · Paused")
                button(tab, "Clear and continue").click()
                state(tab, "Planner · Ready")
                settled = workshop_view(site, tab, "plan")
                assert settled["delivered"] and settled["queued"] is None
                assert "Discard" not in json.dumps(settled)
            for url, path in held:
                tab.goto(url)
                expect(tab.get_by_role("alert")).to_contain_text("Unresolved effects", timeout=TIMEOUT)
                body = tab.request.get(url.replace("/t/", "/api/threads/") + "/" + path).json()
                assert body["recovery"]["action"] is None and "probe" not in json.dumps(body)
                for action in ("interrupt", "reopen", "resume"):
                    assert workshop_submit(tab, path, action, {"snapshot": body["snapshot"]}) == 409
            assert (site.data / "effects").read_bytes() == effects
            site.crash()
    context.close()


def verify_checklist(site, browser):
    import sqlite3
    context = browser.new_context(ignore_https_errors=True, viewport={"width": 1280, "height": 820})
    tab = context.new_page()
    mobile = context.new_page()
    mobile.set_viewport_size({"width": 390, "height": 844})
    wire = []
    for page in (tab, mobile):
        page.on("websocket", lambda ws: ws.on("framereceived", lambda frame: wire.append(str(frame))))

    def send(page, text, version, statuses):
        users = page.locator("article.user")
        before = users.count()
        editor(page).fill(text)
        button(page, "Send").click()
        expect(users).to_have_count(before + 1, timeout=TIMEOUT)
        expect(users.last).to_have_text(text)
        state(page, "Ready")
        listing = page.get_by_role("list", name="Working checklist")
        expect(listing.locator("strong")).to_have_text(statuses, timeout=TIMEOUT)
        assert page.evaluate("document.documentElement.scrollWidth <= innerWidth")
        saved = snapshot(page)["checklist"]
        assert saved["version"] == version
        assert [i["id"] for i in saved["items"]] == ["v1-1", "v1-2"]
        return saved

    with site.running():
        tab.goto(site.origin)
        pair(tab, site)
        state(tab, "Ready")
        tab.get_by_label("Agent", exact=True).select_option("Checklist")
        send(tab, "Plan\nReview slides\nSend invitations", 1, ["Pending", "Pending"])
        link = tab.url
        active = send(tab, "Start 1", 2, ["In progress", "Pending"])
        assert send(tab, "Plan\n" + "x" * 121, 2, ["In progress", "Pending"]) == active
        expect(tab.get_by_text("Checklist request rejected.", exact=True)).to_be_visible()
        button(tab, "＋ New chat").click()
        tab.get_by_label("Agent", exact=True).select_option("Checklist")
        send(tab, "Plan\nOther item\nOther work", 1, ["Pending", "Pending"])
        assert "Review slides" not in tab.locator("main").inner_text()
        other = tab.url
        site.crash()

    with site.running():
        mobile.goto(link)
        pair(mobile, site)
        state(mobile, "Ready")
        assert snapshot(mobile)["checklist"] == active
        send(mobile, "Done 1", 3, ["Done", "Pending"])
        finished = send(mobile, "Done 2", 4, ["Done", "Done"])
        assert send(mobile, "Done 2", 4, ["Done", "Done"]) == finished
        expect(mobile.get_by_text("Checklist already up to date.", exact=True)).to_be_visible()
        mobile.reload()
        state(mobile, "Ready")
        expect(mobile.locator(".checklist summary")).to_contain_text("2 of 2 done")
        mobile.wait_for_function("""() => {
          const log = document.querySelector("main");
          return log.scrollHeight - log.clientHeight - log.scrollTop < 2;
        }""", timeout=TIMEOUT)
        assert snapshot(mobile)["checklist"] == finished
        tab.goto(other)
        state(tab, "Ready")
        assert snapshot(tab)["checklist"]["version"] == 1
        assert "Review slides" not in tab.locator(".checklist").inner_text()
        assert "Other item" not in mobile.locator(".checklist").inner_text()
        with sqlite3.connect(f"file:{site.data}/agentfletch.db?mode=ro", uri=True) as db:
            assert db.execute("SELECT count(*) FROM ToolInvocations WHERE Name='write_todo' AND Status=3").fetchone() == (6,)
        marker = site.data / (link.split("/")[-1] + ".thread")
        marker.write_text("Outline")
        assert mobile.request.get(site.origin + "/api/threads/" + marker.stem + "/queue").status == 404
        for private in ("write_todo", "tool_execution", "toolResult", "expectedVersion", "todo.v1"):
            assert private not in json.dumps(wire)
    context.close()


def verify_author(site, browser):
    import hashlib
    import sqlite3
    import subprocess

    label = "Skill Author · ddgs-docs"
    command = "Draft ddgs-docs"
    approved = (Path(__file__).resolve().parents[2] / "samples/SkillCreator/example.md").read_bytes()
    parent = site.data / "drafts"
    site.data.mkdir(mode=0o700)
    parent.mkdir(mode=0o700)
    root = parent / "ddgs-docs"
    file = root / "SKILL.md"
    sibling = parent / "untouched"
    sibling.write_bytes(b"unchanged")

    def validator(action):
        return subprocess.check_output(["/usr/bin/python3", "-ISB", site.output / "Creator/draft.py",
                                        action, parent, root.name], env={}, text=True, timeout=10).strip()

    assert validator("reserve") == "reserved"
    context = browser.new_context(ignore_https_errors=True, viewport={"width": 1280, "height": 820})
    desktop, mobile = context.new_page(), context.new_page()
    mobile.set_viewport_size({"width": 390, "height": 844})
    wire = []

    def start(tab, name=label, text=command):
        state(tab, "Ready")
        tab.get_by_label("Agent", exact=True).select_option(name)
        editor(tab).fill(text)
        button(tab, "Send").click()

    def reply(tab):
        return tab.locator("article:not(.user,.stream) af-markdown").last

    def review(tab):
        button(tab, "Review draft").click()
        panel = tab.get_by_role("dialog", name="SKILL.md")
        expect(panel).to_be_visible()
        return panel

    def preview(tab):
        panel = review(tab)
        expect(panel).to_contain_text("Validated snapshot")
        expect(panel).to_contain_text("Inactive")
        expect(panel).to_contain_text(hashlib.sha256(approved).hexdigest())
        assert panel.locator("pre").text_content().encode() == approved
        expect(panel.locator("a,script,img,af-markdown")).to_have_count(0)
        assert panel.evaluate("p => p.scrollWidth <= p.clientWidth && p.offsetWidth <= innerWidth")
        button(tab, "Close").click()

    def confirmed():
        with sqlite3.connect(f"file:{site.data}/agentfletch.db?mode=ro", uri=True) as db:
            return db.execute("""SELECT lower(r.ThreadId), t.RunId, t.CallId, t.Name FROM ToolInvocations t
                JOIN Runs r ON r.Id=t.RunId WHERE t.Status=3""").fetchall()

    with site.running(author=root.name):
        desktop.goto(site.origin)
        pair(desktop, site)
        start(desktop, "Echo")
        expect(reply(desktop)).to_have_text(command)
        echo = desktop.url.split("/")[-1]
        state(desktop, "Ready")
        assert desktop.evaluate("""async path => {
          const xsrf = document.cookie.split('; ').find(x => x.startsWith('__Host-XSRF-TOKEN=')).split('=')[1];
          return (await fetch(path, {method:'POST', headers:{'X-XSRF-TOKEN':xsrf}})).status;
        }""", "/api/threads/" + echo + "/draft-review") == 404
        for tab in (desktop, mobile):
            tab.on("websocket", lambda ws: ws.on("framereceived", lambda data: wire.append(str(data))))
        button(desktop, "＋ New chat").click()
        for request in ("Propose metadata only for public docs", "Propose a skill for private docs"):
            start(desktop, text=request)
            expect(reply(desktop)).to_contain_text("No approved proposal")
            state(desktop, "Ready")
            panel = review(desktop)
            expect(panel).to_contain_text("No matching write")
            expect(panel.locator("pre")).to_have_count(0)
            button(desktop, "Close").click()
            button(desktop, "＋ New chat").click()
        start(desktop, text="Propose a test plan for search challenges")
        expect(reply(desktop)).to_contain_text("blocked HTTP 202")
        state(desktop, "Ready")
        desktop.reload()
        state(desktop, "Ready")
        panel = review(desktop)
        expect(panel).to_contain_text("Proposal only")
        assert panel.locator("pre").text_content().encode() == approved
        button(desktop, "Close").click()
        editor(desktop).fill(command)
        button(desktop, "Send").click()
        expect(reply(desktop)).to_contain_text("No write requested")
        assert not (site.data / "ddgs-docs-v1.claim").exists()
        button(desktop, "＋ New chat").click()
        start(desktop, text="Draft ../escape")
        expect(reply(desktop)).to_contain_text("No write requested")
        assert not list(root.iterdir()) and not confirmed()
        button(desktop, "＋ New chat").click()
        mobile.goto(site.origin)
        start(desktop)
        start(mobile)
        for tab in (desktop, mobile):
            expect(reply(tab)).to_contain_text("draft", ignore_case=True)
            state(tab, "Ready")
            assert snapshot(tab)["checklist"] is None
            assert tab.evaluate("document.documentElement.scrollWidth <= innerWidth")
        winner, = [tab for tab in (desktop, mobile) if "Validation passed" in reply(tab).inner_text()]
        expect(reply(winner)).to_contain_text("drafts/ddgs-docs/SKILL.md")
        expect(reply(winner)).to_contain_text("not active")
        link = winner.url
        thread = link.split("/")[-1]
        endpoint = "/api/threads/" + thread + "/draft-review"
        site.request(endpoint, 401, "POST")
        assert desktop.request.post(site.origin + endpoint).status == 403
        loser = mobile if winner == desktop else desktop
        other = review(loser)
        expect(other).to_contain_text("No matching write")
        expect(other.locator("pre")).to_have_count(0)
        button(loser, "Close").click()
        preview(winner)
        rows = confirmed()
        assert rows == [(thread, rows[0][1], "draft", "write_file")]
        assert file.read_bytes() == approved and list(root.iterdir()) == [file]
        original = file.stat()
        winner.reload()
        state(winner, "Ready")
        expect(reply(winner)).to_contain_text("Validation passed")
        preview(winner)
        assert confirmed() == rows
    assert validator("validate") == hashlib.sha256(approved).hexdigest()

    with site.running(author=root.name):
        desktop.goto(link)
        pair(desktop, site)
        state(desktop, "Ready")
        expect(reply(desktop)).to_contain_text("Validation passed")
        preview(desktop)
        mobile.goto(link)
        state(mobile, "Ready")
        preview(mobile)
        button(desktop, "＋ New chat").click()
        start(desktop)
        expect(reply(desktop)).to_contain_text("No new draft confirmed")
        assert file.stat().st_ino == original.st_ino and file.read_bytes() == approved
        assert confirmed() == rows and sibling.read_bytes() == b"unchanged"
    claim = site.data / "ddgs-docs-v1.claim"
    original_claim = claim.read_bytes()
    claim.write_bytes(bytes(16))
    with site.running(author=root.name):
        desktop.goto(link)
        pair(desktop, site)
        state(desktop, "Ready")
        panel = review(desktop)
        expect(panel).to_contain_text("No matching write")
        expect(panel.locator("pre")).to_have_count(0)
    claim.write_bytes(original_claim)
    # Valid structure with an unreviewed instruction and hostile markup.
    file.write_bytes(approved + b"\n<img src=x onerror=alert(1)> PRIVATE_CANARY\n")
    with site.running(author=root.name):
        desktop.goto(link)
        pair(desktop, site)
        state(desktop, "Ready")
        panel = review(desktop)
        expect(panel).to_contain_text("digest no longer matches")
        expect(panel.locator("pre,img")).to_have_count(0)
        assert "PRIVATE_CANARY" not in panel.inner_text()
        button(desktop, "Close").click()
    # An operator moving the file while stopped must not re-arm the write.
    file.rename(parent / "review-copy")
    with site.running(author=root.name):
        desktop.goto(link)
        pair(desktop, site)
        state(desktop, "Ready")
        panel = review(desktop)
        expect(panel).to_contain_text("draft is missing")
        expect(panel.locator("pre")).to_have_count(0)
        button(desktop, "Close").click()
        button(desktop, "＋ New chat").click()
        start(desktop)
        expect(reply(desktop)).to_contain_text("No new draft confirmed")
        assert not list(root.iterdir()) and confirmed() == rows
    with site.running():
        site.request("/api/session", 204, "POST", {"code": site.code()})
        assert label not in json.loads(site.request("/api/agents"))
        site.request(endpoint, 404, "POST")
        site.request("/api/threads", 400, "POST", {"agentId": label})
        site.request("/ws/" + thread, 404, upgrade=True)
        site.request("/api/threads/" + thread + "/queue", 404)
    assert not any(s in json.dumps(wire) for s in
                   ("toolCall", "toolResult", "write_file", "skill-creator", "ddgs==", str(site.data)))
    context.close()


if __name__ == "__main__":
    binary = os.environ.get("CHROMIUM") or shutil.which("chromium") or shutil.which("google-chrome")
    if not binary or not __debug__:
        sys.exit("Use normal Python and point CHROMIUM to an installed browser.")
    with TemporaryDirectory() as folder, sync_playwright() as playwright:
        client = playwright.chromium.launch(executable_path=binary)
        try:
            if sys.platform == "linux":
                verify_author(Site(Path(sys.argv[1]), Path(folder) / "author"), client)
            verify_markdown(Site(Path(sys.argv[1]), Path(folder) / "markdown"), client)
            verify(Site(Path(sys.argv[1]), folder), client)
            verify_checklist(Site(Path(sys.argv[1]), Path(folder) / "checklist"), client)
            verify_recovery(Site(Path(sys.argv[1]), Path(folder) / "crash"), client)
            verify_reservations(Site(Path(sys.argv[1]), Path(folder) / "reserved"), client)
            verify_handoff(Site(Path(sys.argv[1]), Path(folder) / "review"), client)
            verify_linked(Site(Path(sys.argv[1]), Path(folder) / "linked"), client)
            verify_background(Site(Path(sys.argv[1]), Path(folder) / "background"), client)
            print("PASS Chromium", client.version, "desktop + mobile, checklist, Pi queue, restart, reconnect, crash recovery, sign-out, handoff, linked and detached clarification")
        finally:
            client.close()
