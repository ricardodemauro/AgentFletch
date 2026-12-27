"""One JSON request on stdin. Never follow a result or a redirect."""
import json
import os
import re
import ssl
import sys
from urllib.parse import unquote, urlsplit

import primp
from ddgs.ddgs import DDGS
from ddgs.engines.duckduckgo import Duckduckgo
from ddgs.exceptions import DDGSException, TimeoutException
from ddgs.results import TextResult


class RawLinkResult(TextResult):
    # Preserve query delimiters until we have isolated the encoded destination.
    # Keep DDGS text normalization without changing its shared class dictionary.
    _normalizers = {k: v for k, v in TextResult._normalizers.items() if k != "href"}


class StrictDuck(Duckduckgo):
    result_type = RawLinkResult
    failure = None

    def is_challenge(self, page):
        if "anomaly.js" not in page:
            return False
        tree = self.extract_tree(page)
        return any(re.fullmatch(r"(?:(?:https:)?//duckduckgo[.]com)?/anomaly[.]js(?:[?].*)?", src)
                   for src in tree.xpath("//form/@action | //script/@src"))

    def request(self, method, url, *, data):
        # 9.16.1 ignores safesearch in Duckduckgo.build_payload.
        try:
            response = self.http_client.request(
                method, url, data={**data, "kp": "1"}, follow_redirects=False)
        except DDGSException as exc:
            # DDGS aggregates engine failures. Keep only a safe category.
            cause = exc.__cause__
            if isinstance(cause, primp.DNSError):
                self.failure = "DNS failure"
            elif isinstance(cause, ssl.SSLError):
                self.failure = "TLS failure"
            elif isinstance(cause, primp.ConnectError):
                self.failure = "Connection failure"
            elif isinstance(exc, TimeoutException):
                self.failure = "DDGS timeout"
            raise

        status = response.status_code
        if status == 429:
            self.failure = "Rate limited (HTTP 429)"
        elif status in (200, 202) and self.is_challenge(response.text):
            self.failure = f"Access challenge (HTTP {status})"
        elif status != 200:
            self.failure = f"Unexpected HTTP {status}"
        elif 'class="no-results' in response.text:
            self.failure = "No results"
        else:
            # Used only if DDGS fails to extract records from a 200 response.
            self.failure = "Unrecognized results page"
            return response.text
        return None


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
        if len(url) > 4096:
            continue
        # Accept a single encoded target with only the optional tracking hash.
        if url.startswith(("//duckduckgo.com/l/?", "https://duckduckgo.com/l/?")):
            match = re.fullmatch(r"uddg=((?:[a-zA-Z0-9._~-]|%[a-fA-F0-9]{2})+)(?:&rut=[a-zA-Z0-9_-]+)?",
                                 url.split("?", 1)[1])
            if not match:
                continue
            try:
                url = unquote(match[1], errors="strict")
            except UnicodeDecodeError:
                continue
        if not title or len(url) > 1024 or any(
                not c.isprintable() or c in ' <>"\\' for c in url):
            continue
        try:
            parts = urlsplit(url)
            if (parts.scheme not in ("http", "https") or not parts.hostname
                    or parts.username is not None or parts.port is not None
                    or "%" in parts.netloc or parts.netloc.endswith(":")
                    or (parts.hostname == "duckduckgo.com" and parts.path == "/l/")):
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
    except DDGSException as exc:
        fallback = "DDGS timeout" if isinstance(exc, TimeoutException) else "DDGS request failed"
        return {"error": client.engine.failure or fallback}
    hits = sanitize(rows, limit)
    return {"hits": hits} if hits else {"error": "No usable results"}


if __name__ == "__main__":
    try:
        print(json.dumps(search(json.loads(sys.stdin.buffer.read(2048)))))
    except (KeyError, TypeError, ValueError):
        print(json.dumps({"error": "Invalid search data"}))
