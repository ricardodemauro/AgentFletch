"""Optional protocol checks with the real library and a fake HTTP response."""
import unittest
from types import SimpleNamespace
from unittest.mock import patch

from search import search


class SearchTests(unittest.TestCase):
    @patch("ddgs.http_client.HttpClient.request")
    def test_reject_before_io(self, request):
        for query, limit in [(" ", 1), ("a" * 161, 1), ("a", True), ("a", 4), ("a", 0)]:
            self.assertIn("error", search(dict(query=query, limit=limit)))
        request.assert_not_called()

    @patch("ddgs.http_client.HttpClient.request")
    def test_protocol(self, request):
        request.return_value = SimpleNamespace(status_code=200, text="""
        <div class="body"><h2>Unsafe</h2><a href="javascript:alert(1)">skip</a></div>
        <div class="body"><h2>Docs</h2><a href="https://example.org/a?q=x#f">A&#x202e;B</a></div>
        <div class="body"><h2>Login</h2><a href="https://user@example.org">skip</a></div>""")
        self.assertEqual(search(dict(query="Docs", limit=3)), {
            "hits": [dict(title="Docs", url="https://example.org/a", snippet="AB")]})
        request.assert_called_once_with("POST", "https://html.duckduckgo.com/html/",
                                        data={"q": "Docs", "b": "", "l": "us-en", "kp": "1"},
                                        follow_redirects=False)

    @patch("ddgs.http_client.HttpClient.request")
    def test_no_retry(self, request):
        request.return_value = SimpleNamespace(status_code=429)
        self.assertEqual(search(dict(query="Docs", limit=1)), {"error": "No results (HTTP 429)"})
        request.assert_called_once()
