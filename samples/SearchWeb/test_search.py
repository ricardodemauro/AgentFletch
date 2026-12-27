"""Optional protocol checks with the real library and a fake HTTP response."""
import os
import ssl
import unittest
from types import SimpleNamespace
from unittest.mock import patch
from urllib.parse import quote

import primp

from search import DuckOnly, search


ROUTE = {"SEARCH_PROXY": "http://route.invalid:8080", "SEARCH_CA": "/trusted/ca.pem"}


@patch.dict(os.environ, ROUTE, clear=True)
class SearchTests(unittest.TestCase):
    @patch("ddgs.http_client.HttpClient.request")
    def test_reject_before_io(self, request):
        for query, limit in [(" ", 1), ("a" * 161, 1), ("a", True), ("a", 4), ("a", 0)]:
            self.assertIn("error", search(dict(query=query, limit=limit)))
        request.assert_not_called()

    @patch("ddgs.http_client.primp.Client")
    @patch("search.ssl.create_default_context")
    def test_protocol(self, context, client):
        request = client.return_value.request
        request.return_value = SimpleNamespace(status_code=200, content=b"", text="""
        <div class="body"><h2>Unsafe</h2><a href="javascript:alert(1)">skip</a></div>
        <div class="body"><h2>Docs</h2><a href="https://example.org/a?q=x#f">A&#x202e;B</a></div>
        <div class="body"><h2>Login</h2><a href="https://user@example.org">skip</a></div>""")
        self.assertEqual(search(dict(query="Docs", limit=3)), {
            "hits": [dict(title="Docs", url="https://example.org/a", snippet="AB")]})
        context.assert_called_once_with(cafile=ROUTE["SEARCH_CA"])
        client.assert_called_once_with(proxy=ROUTE["SEARCH_PROXY"], timeout=6,
                                       impersonate="random", impersonate_os="random",
                                       verify=True, ca_cert_file=ROUTE["SEARCH_CA"])
        request.assert_called_once_with("POST", "https://html.duckduckgo.com/html/",
                                        data={"q": "Docs", "b": "", "l": "us-en", "kp": "1"},
                                        follow_redirects=False)

    @patch("ddgs.http_client.primp.Client")
    @patch("search.ssl.create_default_context")
    def test_response_categories_without_retry(self, context, client):
        request = client.return_value.request
        for status, page, expected in [
            (202, '<form action="//duckduckgo.com/anomaly.js?x=test">canary', "Access challenge (HTTP 202)"),
            (200, '<script src="/anomaly.js">', "Access challenge (HTTP 200)"),
            (202, "", "Unexpected HTTP 202"),
            (403, "canary", "Unexpected HTTP 403"),
            (429, "", "Rate limited (HTTP 429)"),
            (200, '<div class="no-results">', "No results"),
            (200, "<html>changed markup</html>", "Unrecognized results page"),
        ]:
            with self.subTest(status=status, expected=expected):
                request.reset_mock()
                request.return_value = SimpleNamespace(status_code=status, content=b"", text=page)
                self.assertEqual(search(dict(query="Docs", limit=1)), {"error": expected})
                request.assert_called_once()

    @patch("ddgs.http_client.primp.Client")
    @patch("search.ssl.create_default_context")
    def test_wrapped_links_through_parser(self, context, client):
        client.return_value.request.return_value = SimpleNamespace(status_code=200, content=b"", text="""
        <div class="body"><h2>Docs</h2><a href="//duckduckgo.com/l/?uddg=https%3A%2F%2Fexample.org%2Fdocs%3Fx%3D1&amp;rut=test">Snippet</a></div>
        <div class="body"><h2>Fake</h2><a href="https://duckduckgo.com/l/?uddg=javascript%3Aalert(1)">skip</a></div>
        <div class="body"><h2>Login</h2><a href="//duckduckgo.com/l/?uddg=https%3A%2F%2Fuser%40example.org">skip</a></div>""")
        self.assertEqual(search(dict(query="Docs", limit=3)), {
            "hits": [dict(title="Docs", url="https://example.org/docs", snippet="Snippet")]})
        client.return_value.request.assert_called_once()

    @patch("ddgs.http_client.primp.Client")
    @patch("search.ssl.create_default_context")
    def test_preserve_url_boundaries_through_parser(self, context, client):
        request = client.return_value.request
        wrapper = "//duckduckgo.com/l/?uddg="
        for href, expected in [
            (wrapper + quote("https://example.org&user@actual.invalid/doc", safe=""), None),
            (wrapper + quote("https://example.org/A&B", safe=""), "https://example.org/A&B"),
            ("https:" + wrapper + "https%3A%2F%2Fexample.org%2FA%26B&amp;rut=hash", "https://example.org/A&B"),
            (wrapper + "https%3A%2F%2Fexample.org%2F%FF", None),
            (wrapper + "https%3A%2F%2Fexample.org%2F%2", None),
            (wrapper + quote("https://example.org/A%26B", safe=""), "https://example.org/A%26B"),
            (wrapper + "https%3A%2F%2Fexample.org&amp;uddg=https%3A%2F%2Fother.invalid", None),
            (wrapper + "https%3A%2F%2Fexample.org&amp;user@actual.invalid/doc", None),
            (wrapper + "https%3A%2F%2Fexample.org%3A443%2Fdoc", None),
            ("https://example.org/anomaly.js", "https://example.org/anomaly.js"),
        ]:
            with self.subTest(href=href):
                page = f'<div class="body"><h2>Docs</h2><a href="{href}">Snippet</a></div>'
                request.return_value = SimpleNamespace(status_code=200, content=b"", text=page)
                reply = search(dict(query="Docs", limit=1))
                if expected is None:
                    self.assertEqual(reply, {"error": "No usable results"})
                else:
                    self.assertEqual(reply, {"hits": [dict(title="Docs", url=expected, snippet="Snippet")]})

    @patch("ddgs.http_client.primp.Client")
    def test_required_route(self, client):
        with self.assertRaises(ValueError):
            DuckOnly()._get_engines("text", "duckduckgo")
        with self.assertRaises(ValueError):
            DuckOnly(proxy=ROUTE["SEARCH_PROXY"], verify=False)._get_engines("text", "duckduckgo")
        with self.assertRaises(ValueError):
            DuckOnly(proxy=ROUTE["SEARCH_PROXY"])._get_engines("text", "auto")
        for proxy in ["", "tb", "direct", "socks5://route.invalid:1080",
                      "http://canary@route.invalid:123", "http://route.invalid:65536"]:
            os.environ["SEARCH_PROXY"] = proxy
            self.assertEqual(search(dict(query="Docs", limit=1)),
                             {"error": "Invalid required transport"})
        os.environ.update(ROUTE, SEARCH_CA=__file__)
        self.assertEqual(search(dict(query="Docs", limit=1)), {"error": "Invalid required transport"})
        client.assert_not_called()

    @patch("ddgs.http_client.primp.Client")
    @patch("search.ssl.create_default_context")
    def test_proxy_failure_is_private(self, context, client):
        request = client.return_value.request
        for kind, expected in [(primp.DNSError, "DNS failure"), (ssl.SSLError, "TLS failure"),
                               (primp.ConnectError, "Connection failure"),
                               (primp.TimeoutError, "DDGS timeout"),
                               (RuntimeError, "DDGS request failed")]:
            with self.subTest(kind=kind):
                request.reset_mock()
                request.side_effect = kind("canary")
                self.assertEqual(search(dict(query="Docs", limit=1)), {"error": expected})
                request.assert_called_once()
