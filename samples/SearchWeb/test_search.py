"""Optional protocol checks with the real library and a fake HTTP response."""
import os
import unittest
from types import SimpleNamespace
from unittest.mock import patch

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

    @patch("ddgs.http_client.HttpClient.request")
    @patch("search.ssl.create_default_context")
    @patch("ddgs.http_client.primp.Client")
    def test_no_retry(self, client, context, request):
        request.return_value = SimpleNamespace(status_code=429)
        self.assertEqual(search(dict(query="Docs", limit=1)), {"error": "No results (HTTP 429)"})
        request.assert_called_once()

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
        client.return_value.request.side_effect = RuntimeError("canary")
        self.assertEqual(search(dict(query="Docs", limit=1)), {"error": "DDGS request failed"})
        client.assert_called_once()
        client.return_value.request.assert_called_once()
