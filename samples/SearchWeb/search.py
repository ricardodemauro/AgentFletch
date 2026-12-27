"""One JSON request on stdin. Never follow a result or a redirect."""
import json
import os
import re
import ssl
import sys
from urllib.parse import urlsplit

from ddgs.ddgs import DDGS
from ddgs.engines.duckduckgo import Duckduckgo
from ddgs.exceptions import DDGSException, TimeoutException


class StrictDuck(Duckduckgo):
    status = None

    def request(self, method, url, *, data):
        # 9.16.1 ignores safesearch in Duckduckgo.build_payload.
        response = self.http_client.request(
            method, url, data={**data, "kp": "1"}, follow_redirects=False)
        self.status = response.status_code
        return response.text if self.status == 200 else None


class DuckOnly(DDGS):
    def _get_engines(self, category, backend):
        # Prevent DDGS falling back to "auto" on an unavailable backend.
        if (category, backend) != ("text", "duckduckgo"):
            raise ValueError("Unsupported backend")
        if not self._proxy or not self._verify:
            raise ValueError("Verified proxy transport required")
        self.engine = StrictDuck(timeout=self._timeout, proxy=self._proxy, verify=self._verify)
        return [self.engine]


def clean(value, limit):
    text = "".join(c if c.isprintable() else " " for c in value)
    return " ".join(text.split())[:limit]


def sanitize(rows, limit):
    hits = []
    for row in rows[:limit]:
        title = clean(row["title"], 160)
        url = row["href"]
        if not title or len(url) > 1024 or any(
                not c.isprintable() or c in ' <>"\\' for c in url):
            continue
        try:
            parts = urlsplit(url)
            if (parts.scheme not in ("http", "https") or not parts.hostname
                    or parts.username is not None or parts.port is not None):
                continue
        except ValueError:
            continue
        hits.append(dict(title=title, url=parts._replace(query="", fragment="").geturl(),
                         snippet=clean(row["body"], 320)))
    return hits


def search(request):
    query, limit = request["query"], request["limit"]
    if (not isinstance(query, str) or not query.strip() or len(query) > 160
            or not query.isprintable() or type(limit) is not int or not 1 <= limit <= 3):
        return {"error": "Invalid search input"}
    proxy = os.environ.get("SEARCH_PROXY", "")
    ca = os.environ.get("SEARCH_CA", "")
    try:
        if (not re.fullmatch(r"https?://[a-z0-9.-]+:[0-9]{1,5}", proxy)
                or not urlsplit(proxy).port or not os.path.isabs(ca)):
            raise ValueError
        ssl.create_default_context(cafile=ca)
    except (OSError, ValueError):
        return {"error": "Invalid required transport"}
    client = DuckOnly(timeout=6, proxy=proxy, verify=ca)
    try:
        rows = client.text(query, backend="duckduckgo", safesearch="on", max_results=limit)
    except TimeoutException:
        return {"error": "DDGS timeout"}
    except DDGSException as exc:
        if client.engine.status is not None:
            return {"error": f"No results (HTTP {client.engine.status})"}
        return {"error": "DDGS request failed" if str(exc) != "No results found." else "No results"}
    hits = sanitize(rows, limit)
    return {"hits": hits} if hits else {"error": "No usable results"}


if __name__ == "__main__":
    try:
        print(json.dumps(search(json.loads(sys.stdin.buffer.read(2048)))))
    except (KeyError, TypeError, ValueError):
        print(json.dumps({"error": "Invalid search data"}))
