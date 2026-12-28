"""Opt-in Chromium integration against the real published host with offline provider HTTP."""
import json
import os
from pathlib import Path
import shutil
import sys
from tempfile import TemporaryDirectory

from playwright.sync_api import expect, sync_playwright
from browser import button, editor, pair, state, snapshot, TIMEOUT
from published import Site


def verify(site, fixture, browser):
    for name in ['AgentFletch.Web.dll', *[p.relative_to(site.output) for p in (site.output / 'wwwroot').iterdir()]]:
        assert (site.output / name).read_bytes() == (fixture / name).read_bytes()
    assert not (site.output / 'ProviderFixture.dll').exists()
    context = browser.new_context(ignore_https_errors=True, viewport={"width": 1280, "height": 820})
    tab, phone = context.new_page(), context.new_page()
    phone.set_viewport_size({"width": 390, "height": 844})
    wire = []
    for page in (tab, phone):
        page.on("websocket", lambda ws: ws.on("framereceived", lambda value: wire.append(str(value))))
        page.add_init_script("""
          window.WebSocket = class extends WebSocket {
            set onmessage(handler) {
              window.connection = this;
              super.onmessage = event => {
                const frame = JSON.parse(event.data);
                if (window.drop && frame.type === 'response' && frame.command === 'prompt') return;
                handler(event);
              };
            }
          }
        """)

    def choose(agent, provider, model_name="GPT-OSS 120B"):
        tab.get_by_label("Agent", exact=True).select_option(agent)
        model = tab.get_by_label("Model", exact=True)
        expect(button(tab, "Send")).to_be_disabled()
        model.select_option(label=provider + " · " + model_name)
        expect(tab.locator(".routing")).to_contain_text(provider)

    def send(page, prompt):
        editor(page).fill(prompt)
        button(page, "Send").click()
        expect(page.locator("article.user").last).to_have_text(prompt, timeout=TIMEOUT)

    def count():
        return (site.data / "dispatches").read_text().splitlines()

    def clean():
        for path in ["/api/models", "/api/agents", "/api/threads"]:
            wire.append(tab.request.get(site.origin + path).text())
        for sentinel in ("fixture-ollama-secret", "fixture-router-secret", "private-reasoning"):
            assert sentinel not in json.dumps(wire) and sentinel not in tab.content()
            assert all(sentinel.encode() not in path.read_bytes() for path in site.data.iterdir() if path.is_file())

    with site.running(fixture):
        tab.goto(site.origin)
        pair(tab, site)
        state(tab, "Ready")
        choose("Assistant", "Ollama")
        send(tab, "Plan")
        expect(tab.get_by_text("Ollama Assistant ready", exact=True)).to_be_visible(timeout=TIMEOUT)
        link = tab.url
        root = link.split("/")[-1]
        assert count() == ["Ollama"]
        assert any('text_delta' in str(f) for f in wire)
        button(tab, "＋ New chat").click()
        choose("Editor", "OpenRouter")
        send(tab, "Polish")
        expect(tab.get_by_text("Router Editor ready", exact=True)).to_be_visible(timeout=TIMEOUT)
        assert count() == ["Ollama", "Router"]
        route = tab.url
        for prompt in ("Denied", "Mismatch", "Missing", "Tools", "Oversize", "Reflect"):
            state(tab, "Ready")
            send(tab, prompt)
            state(tab, "Ready")
            expect(tab.get_by_role("alert")).to_contain_text("No fallback")
            assert snapshot(tab)["status"] == "Failed"
        assert count() == ["Ollama"] + ["Router"] * 7
        clean()
    # Actual production entry point with neither key. No model admission.
    with site.running():
        phone.goto(link)
        pair(phone, site)
        state(phone, "Read only")
        expect(phone.get_by_text("Ollama Assistant ready", exact=True)).to_be_visible()
        expect(button(phone, "Send")).to_have_count(0)
        extra = context.new_page()
        extra.goto(site.origin)
        state(extra, "Ready")
        extra.get_by_label("Agent", exact=True).select_option("Editor")
        expect(extra.get_by_label("Model", exact=True)).to_be_disabled()
        editor(extra).fill("Cannot send")
        expect(button(extra, "Send")).to_be_disabled()
        extra.close()
        assert phone.evaluate("document.documentElement.scrollWidth <= innerWidth")
        history = '/api/threads/' + root + '/history'
        site.request(history, 401)
        phone.evaluate("""async () => { await fetch('/api/session', {method:'DELETE',
            headers:{'X-XSRF-TOKEN':document.cookie.split('__Host-XSRF-TOKEN=')[1].split(';')[0]}}); }""")
        site.request('/api/session', 204, 'POST', {'code': site.code()})
        site.request('/ws/' + root, 404, upgrade=True)
        target = '/api/threads/' + root
        saved = json.loads(site.request(target + '/queue'))
        site.request(target + '/drain', 409, 'POST', {'snapshot': saved['snapshot']})
        marker = site.data / (root + '.thread')
        original = marker.read_bytes()
        marker.write_bytes((site.data / (route.split('/')[-1] + '.thread')).read_bytes())
        site.request(history, 404)
        marker.write_bytes(original)
        assert count() == ["Ollama"] + ["Router"] * 7
    with site.running(fixture):
        tab.goto(link)
        pair(tab, site)
        state(tab, "Ready")
        expect(tab.locator(".remote")).to_contain_text("Ollama")
        send(tab, "Recall")
        expect(tab.get_by_text("Ollama Assistant remembered", exact=True)).to_be_visible(timeout=TIMEOUT)
        phone.goto(link)
        state(phone, "Ready")
        expect(phone.get_by_text("Ollama Assistant remembered", exact=True)).to_have_count(1)
        assert phone.evaluate("document.documentElement.scrollWidth <= innerWidth")
        send(tab, "Hold")
        state(phone, "Working")
        # A second tab cannot force a different model or start another prompt.
        refused = phone.evaluate("""() => new Promise(resolve => {
            const socket = new WebSocket(window.connection.url);
            socket.addEventListener("message", function check(event) {
                const frame = JSON.parse(event.data);
                if (frame.id === 'competing') {
                    socket.close();
                    resolve(!frame.success);
                }
            });
            socket.onopen = () => socket.send(JSON.stringify({id:"competing", type:"prompt", message:"Concurrent"}));
        })""")
        assert refused
        with phone.expect_response("**/queue") as response:
            phone.evaluate("window.connection.close()")
            state(phone, "Disconnected")
            button(phone, "Reconnect").click()
        state(phone, "Working")
        assert response.value.ok
        button(phone, "Stop").click()
        state(tab, "Ready")
        expect(tab.get_by_role("alert")).to_contain_text("without a complete reply")
        assert snapshot(tab)["status"] == "Cancelled"
        tab.evaluate("window.drop = true")
        send(tab, "Lost acknowledgement")
        expect(tab.get_by_text("Ollama Assistant ready", exact=True)).to_have_count(2, timeout=TIMEOUT)
        tab.reload()
        state(tab, "Ready")
        expect(tab.get_by_text("Delivery uncertain", exact=False)).to_be_visible()
        assert count() == ["Ollama"] + ["Router"] * 7 + ["Ollama"] * 3
        button(tab, "＋ New chat").click()
        choose("Editor", "Ollama", "Kimi K2.7 Code")
        send(tab, "Code")
        expect(tab.get_by_text("Ollama Editor ready", exact=True)).to_be_visible(timeout=TIMEOUT)
        expect(tab.locator(".remote")).to_contain_text("Kimi K2.7 Code")
        assert count() == ["Ollama"] + ["Router"] * 7 + ["Ollama"] * 4
        clean()
    context.close()


if __name__ == "__main__":
    binary = os.environ.get("CHROMIUM") or shutil.which("chromium") or shutil.which("google-chrome")
    if not binary or not __debug__:
        sys.exit("Use normal Python and point CHROMIUM to an installed browser.")
    with TemporaryDirectory() as folder, sync_playwright() as playwright:
        client = playwright.chromium.launch(executable_path=binary)
        try:
            verify(Site(sys.argv[1], folder), Path(sys.argv[2]).resolve(), client)
            print("PASS Chromium", client.version, "offline provider routing, persistence, failures and reconnect")
        finally:
            client.close()
