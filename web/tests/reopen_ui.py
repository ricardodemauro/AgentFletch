"""Credential-free child. Only disposable copies of the two synthetic browser cases."""
import json
import os
from pathlib import Path
import re
import sys

from playwright.sync_api import expect, sync_playwright
from providers import check_checklist_events

PROMPTS = {
    "directory": "From our previous exchange, repeat the same reference code from memory. Answer with the code alone.",
    "checklist": "Use write_todo to mark the existing Pack kit item completed. Keep its ID and title unchanged. After saving, confirm its title and status briefly.",
}


def run(case, url):
    assert __debug__ and not any(k in os.environ for k in ("OLLAMA_API_KEY", "OPENROUTER_API_KEY"))
    todo = case == "checklist"
    with sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path="/usr/bin/chromium")
        page = browser.new_page(ignore_https_errors=True, viewport={"width": 390 if todo else 1280, "height": 844})
        site = url.split("/t/")[0]
        page.route("**/*", lambda r: r.continue_() if r.request.url.startswith(site + "/") else r.abort())
        events = []
        page.on("websocket", lambda ws: ws.on("framereceived", lambda frame: events.append(frame)))

        def verify(n):
            expect(page.get_by_role("status")).to_have_text("Ready", timeout=95000)
            assert page.url == url and "GPT-OSS 120B" in page.locator(".tag.remote").inner_text()
            expect(page.locator("article.user")).to_have_count(n)
            replies = page.locator("article:not(.user):not(.stream) af-markdown").all_inner_texts()
            assert len(replies) == n
            state = page.evaluate("async()=> (await fetch('/api/threads/'+location.pathname.split('/')[2]+'/queue')).json()")
            usage = state["directoryUsage"]
            assert state["status"] == "Completed" and usage["complete"]
            assert usage["reported"] == (2*n if todo else n+1) and usage["receipts"] == (n if todo else 1)
            if todo:
                expect(page.locator(".checklist li strong")).to_have_text(["Pending", "Done"][n-1])
                expect(page.locator(".checklist li")).to_contain_text("Pack kit")
                assert "pack kit" in replies[-1].lower() and re.search(["pending", "complet|done"][n-1], replies[-1], re.I)
                first = 'Use write_todo to create one pending checklist item titled exactly "Pack kit". After saving it, confirm the title and status briefly.'
                check_checklist_events(events, [first, PROMPTS[case]])
            else:
                assert all(re.fullmatch(r"[\s*`]*HARBOR-47[\s*`.]*", v, re.I) for v in replies)
                assert not any(k in "".join(events) for k in ("toolCall", "toolResult", "tool_execution", "reasoning", "directory_lookup"))
            return replies

        page.goto(url)
        field = page.get_by_label("Pairing code")
        field.fill(Path("pairing.txt").read_text().strip())
        field.press("Enter")
        before = verify(1)
        events.clear()
        page.get_by_role("textbox", name="Message", exact=True).fill(PROMPTS[case])
        page.get_by_role("button", name="Send", exact=True).click()
        expect(page.locator("article.user")).to_have_count(2, timeout=90000)
        after = verify(2)
        assert after[:1] == before and any(json.loads(e).get("assistantMessageEvent", {}).get("type") == "text_delta" for e in events)
        page.reload()
        assert verify(2) == after
        browser.close()


if __name__ == "__main__":
    try:
        run(*sys.argv[1:])
    except Exception as exc:
        import traceback
        print(type(exc).__name__, [f.lineno for f in traceback.extract_tb(exc.__traceback__) if f.filename == __file__])
        sys.exit(1)
