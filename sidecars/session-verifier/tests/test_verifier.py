import json
import threading
import unittest
import urllib.error
import urllib.request
from http.server import ThreadingHTTPServer
from unittest.mock import patch
from urllib.parse import parse_qs, quote, urlsplit

from session_verifier.protocol import (
    MONOCHROME_CHALLENGE, MONOCHROME_SESSION, allowed_resource, callback_with_grant, challenge_context, grant_from_page,
    grant_from_response, is_monochrome_challenge, monochrome_resource, session_from_response,
)
from session_verifier.server import Handler

CALLBACK = "spotiflac://session-grant?cb_version=v2grant&state=fixture"
CHALLENGE = "https://api.zarz.moe/v2/challenge?id=fixture&cb=" + quote(CALLBACK, safe="")


class ProtocolTests(unittest.TestCase):
    def test_challenge_and_callback_are_bound_to_the_service(self):
        callback, verify = challenge_context(CHALLENGE)
        self.assertEqual(CALLBACK, callback)
        self.assertEqual("https://api.zarz.moe/v2/challenge/verify", verify)
        query = parse_qs(urlsplit(callback_with_grant(callback, "fixture-grant")).query)
        self.assertEqual(["fixture"], query["state"])
        self.assertEqual(["fixture-grant"], query["grant"])

    def test_rejects_other_origins_ports_paths_and_callbacks(self):
        for url in [
            CHALLENGE.replace("https:", "http:"),
            CHALLENGE.replace("api.zarz.moe", "127.0.0.1"),
            CHALLENGE.replace("api.zarz.moe", "api.zarz.moe.evil.test"),
            CHALLENGE.replace("api.zarz.moe", "api.zarz.moe:444"),
            CHALLENGE.replace("api.zarz.moe", "user@api.zarz.moe"),
            CHALLENGE.replace("/challenge?", "/other?"),
            CHALLENGE.replace("spotiflac", "https"),
            CHALLENGE + "&cb=duplicate",
            "https://api.zarz.moe/v2/challenge",
        ]:
            with self.subTest(url=url), self.assertRaises(ValueError):
                challenge_context(url)

    def test_browser_resources_cannot_reach_private_or_unapproved_hosts(self):
        for url in ["http://127.0.0.1/", "https://192.168.1.1/", "file:///etc/passwd", "https://example.test/", "https://api.zarz.moe:123/"]:
            self.assertFalse(allowed_resource(url))
        self.assertTrue(allowed_resource("https://challenges.cloudflare.com/turnstile/v0/api.js"))
        self.assertTrue(allowed_resource(CHALLENGE))

    def test_grant_is_read_from_the_finished_sign_in_link_on_the_page(self):
        page = "Verified, returning to app...\nDidn't return to the app?\nspotiflac://session-grant/?cb_version=v2grant&state=fixture&grant=gr_fixture\nCopy link"
        self.assertEqual("gr_fixture", grant_from_page(page, CALLBACK))
        for text in [
            "Preparing access. Complete the challenge to continue back to the app.",
            "spotiflac://session-grant/?cb_version=v2grant&state=other&grant=gr_wrong",
            "spotiflac://other-host/?state=fixture&grant=gr_wrong",
            "spotiflac://session-grant/?state=fixture",
            "spotiflac://session-grant/?state=fixture&grant=a&grant=b",
            "x" * (64 * 1024 + 1),
        ]:
            with self.subTest(text=text[:60]):
                self.assertIsNone(grant_from_page(text, CALLBACK))
        self.assertIsNone(grant_from_page(page, "spotiflac://session-grant?cb_version=v2grant"))

    def test_only_grant_from_exact_verification_response_is_accepted(self):
        _, verify = challenge_context(CHALLENGE)
        self.assertEqual("fixture-grant", grant_from_response(verify, verify, '{"grant":"fixture-grant"}'))
        for url, body in [
            (verify + "?other=1", '{"grant":"wrong"}'),
            ("https://other.test/verify", '{"grant":"wrong"}'),
            (verify, '{"token":"not-a-grant"}'),
            (verify, '{"code":"not-a-grant"}'),
            (verify, "not json"),
            (verify, "[]"),
            (verify, " " * (16 * 1024 + 1)),
        ]:
            self.assertIsNone(grant_from_response(url, verify, body))

    def test_chromium_canonicalization_preserves_default_port_and_host_case(self):
        _, verify = challenge_context(CHALLENGE.replace("api.zarz.moe", "API.ZARZ.MOE:443"))
        self.assertEqual("https://api.zarz.moe/v2/challenge/verify", verify)
        self.assertEqual("fixture", grant_from_response("https://API.ZARZ.MOE:443/v2/challenge/verify", verify, '{"grant":"fixture"}'))

    def test_grant_validation_rejects_controls_and_unbounded_values(self):
        for grant in ["", "\nvalue", "x" * 8193, None]:
            with self.assertRaises(ValueError):
                callback_with_grant(CALLBACK, grant)


NOW = 1_797_000_000


class MonochromeTests(unittest.TestCase):
    def test_only_the_exact_challenge_page_is_accepted(self):
        self.assertTrue(is_monochrome_challenge(MONOCHROME_CHALLENGE))
        self.assertTrue(is_monochrome_challenge("https://MONOCHROME.ST:443/challenge"))
        for url in [
            "http://monochrome.st/challenge",
            "https://monochrome.st/challenge?next=https://example.test/",
            "https://monochrome.st/challenge/",
            "https://monochrome.st/",
            "https://monochrome.st.evil.test/challenge",
            "https://user@monochrome.st/challenge",
            "https://monochrome.st:8443/challenge",
            "https://apiv2.monochrome.st/challenge",
            None,
        ]:
            with self.subTest(url=url):
                self.assertFalse(is_monochrome_challenge(url))

    def test_browser_reaches_only_the_page_its_api_and_turnstile(self):
        for url in [MONOCHROME_CHALLENGE, MONOCHROME_SESSION, "https://challenges.cloudflare.com/turnstile/v0/api.js"]:
            self.assertTrue(monochrome_resource(url))
        for url in ["https://static.cloudflareinsights.com/beacon.min.js", "https://api.zarz.moe/v2/challenge",
                    "https://example.test/", "http://monochrome.st/challenge", "https://192.0.2.1/"]:
            self.assertFalse(monochrome_resource(url))
        # The two flows keep separate allowlists.
        self.assertFalse(allowed_resource(MONOCHROME_CHALLENGE))

    def test_only_a_usable_session_from_the_exact_session_endpoint_is_accepted(self):
        body = json.dumps({"session": "fixture-session-0123456789", "expires": NOW + 43200})
        self.assertEqual({"session": "fixture-session-0123456789", "expires": NOW + 43200},
                         session_from_response(MONOCHROME_SESSION, body, NOW))
        for url, value in [
            (MONOCHROME_SESSION + "?other=1", body),
            ("https://monochrome.st/session", body),
            ("https://example.test/session", body),
            (MONOCHROME_SESSION, json.dumps({"session": "", "expires": NOW + 43200})),
            (MONOCHROME_SESSION, json.dumps({"session": "short", "expires": NOW + 43200})),
            (MONOCHROME_SESSION, json.dumps({"session": "fixture session with spaces", "expires": NOW + 43200})),
            (MONOCHROME_SESSION, json.dumps({"session": "fixture-session-0123456789", "expires": NOW - 1})),
            (MONOCHROME_SESSION, json.dumps({"session": "fixture-session-0123456789", "expires": NOW + 30 * 24 * 3600})),
            (MONOCHROME_SESSION, json.dumps({"session": "fixture-session-0123456789", "expires": True})),
            (MONOCHROME_SESSION, json.dumps({"session": "fixture-session-0123456789"})),
            (MONOCHROME_SESSION, json.dumps({"token": "fixture-session-0123456789", "expires": NOW + 60})),
            (MONOCHROME_SESSION, "not json"),
            (MONOCHROME_SESSION, "[]"),
            (MONOCHROME_SESSION, " " * (16 * 1024 + 1)),
        ]:
            with self.subTest(url=url, value=value[:60]):
                self.assertIsNone(session_from_response(url, value, NOW))


class ServerTests(unittest.TestCase):
    def setUp(self):
        self.server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        self.thread = threading.Thread(target=self.server.serve_forever, daemon=True)
        self.thread.start()
        self.url = "http://127.0.0.1:" + str(self.server.server_port)

    def tearDown(self):
        self.server.shutdown()
        self.server.server_close()
        self.thread.join()

    def post(self, value):
        return urllib.request.urlopen(urllib.request.Request(self.url + "/api/verify", json.dumps(value).encode(), {"Content-Type": "application/json"}))

    def test_health_does_not_start_a_browser(self):
        with patch("session_verifier.server.run_browser") as browser:
            with urllib.request.urlopen(self.url + "/api/health") as response:
                self.assertEqual(200, response.status)
            browser.assert_not_called()

    def test_supported_request_returns_only_callback(self):
        with patch("session_verifier.server.run_browser", return_value={"callback_url": callback_with_grant(CALLBACK, "fixture-grant")}):
            with self.post({"verification_url": CHALLENGE}) as response:
                self.assertEqual("no-store", response.headers["Cache-Control"])
                self.assertEqual(["callback_url"], list(json.load(response)))

    def test_bad_request_never_starts_browser(self):
        with patch("session_verifier.server.run_browser") as browser:
            with self.assertRaises(urllib.error.HTTPError) as error:
                self.post({"verification_url": "http://127.0.0.1/private"})
            self.assertEqual(400, error.exception.code)
            browser.assert_not_called()

    def test_monochrome_request_returns_only_the_session(self):
        output = json.dumps({"session": "fixture-session-0123456789", "expires": NOW, "debug": "dropped"}).encode()
        with patch("session_verifier.server.subprocess.Popen") as popen, patch("session_verifier.server.os.killpg"):
            popen.return_value.communicate.return_value = (output, None)
            popen.return_value.returncode = 0
            with self.post({"verification_url": MONOCHROME_CHALLENGE}) as response:
                self.assertEqual({"session": "fixture-session-0123456789", "expires": NOW}, json.load(response))
            popen.assert_called_once()

    def test_other_monochrome_pages_never_start_a_browser(self):
        with patch("session_verifier.server.run_browser") as browser:
            for url in [MONOCHROME_CHALLENGE + "?next=1", MONOCHROME_SESSION, "https://monochrome.st/"]:
                with self.subTest(url=url), self.assertRaises(urllib.error.HTTPError) as error:
                    self.post({"verification_url": url})
                self.assertEqual(400, error.exception.code)
            browser.assert_not_called()

    def test_browser_errors_are_redacted(self):
        with patch("session_verifier.server.run_browser", side_effect=RuntimeError("private-grant-value")):
            with self.assertRaises(urllib.error.HTTPError) as error:
                self.post({"verification_url": CHALLENGE})
            self.assertEqual(503, error.exception.code)
            self.assertNotIn("private-grant-value", error.exception.read().decode())


if __name__ == "__main__":
    unittest.main()
