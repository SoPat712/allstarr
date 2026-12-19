"""Exercise the complete browser flow with intercepted fixture responses only."""
import asyncio
import base64
import time
from urllib.parse import parse_qs, quote, urlsplit

from nodriver import cdp
from session_verifier.browser import verify, verify_monochrome
from session_verifier.protocol import MONOCHROME_CHALLENGE


async def main():
    async def respond(page, event):
        url = event.request.url
        content_type = "text/html"
        if urlsplit(url).path.endswith("/challenge/verify"):
            content_type = "application/json"
            body = '{"grant":"fixture-grant"}'
        elif urlsplit(url).hostname == "challenges.cloudflare.com":
            body = '<button style="position:fixed;inset:0" onclick="parent.postMessage(\'verified\',\'*\')">Fixture</button>'
        else:
            body = '''<iframe src="https://challenges.cloudflare.com/fixture" width="300" height="65"></iframe>
            <script>addEventListener('message', () => fetch('/v2/challenge/verify', {method:'POST'}));</script>'''
        await page.send(cdp.fetch.fulfill_request(event.request_id, 200,
            response_headers=[cdp.fetch.HeaderEntry("Content-Type", content_type)],
            body=base64.b64encode(body.encode()).decode()))

    callback = "spotiflac://session-grant?state=fixture&cb_version=v2grant"
    url = "https://api.zarz.moe/v2/challenge?id=fixture&cb=" + quote(callback, safe="")
    result = await verify(url, allowed_request_handler=respond)
    assert parse_qs(urlsplit(result).query)["grant"] == ["fixture-grant"]
    print("Chromium fixture challenge, click, grant capture and cleanup passed")

    async def monochrome(page, event):
        url = event.request.url
        headers = [cdp.fetch.HeaderEntry("Access-Control-Allow-Origin", "*"),
                   cdp.fetch.HeaderEntry("Access-Control-Allow-Headers", "Content-Type")]
        if urlsplit(url).hostname == "apiv2.monochrome.st":
            status, body = (204, "") if event.request.method == "OPTIONS" else (
                200, '{"session":"fixture-session-0123456789","expires":%d}' % (time.time() + 43200))
            headers.append(cdp.fetch.HeaderEntry("Content-Type", "application/json"))
        elif urlsplit(url).hostname == "challenges.cloudflare.com":
            status, body = 200, '<button style="position:fixed;inset:0" onclick="parent.postMessage(\'verified\',\'*\')">Fixture</button>'
            headers.append(cdp.fetch.HeaderEntry("Content-Type", "text/html"))
        else:
            # The widget hands out its token only after the checkbox is clicked, as an interactive challenge does.
            status, body = 200, '''<iframe src="https://challenges.cloudflare.com/fixture" width="300" height="65"></iframe>
            <script>let token = ''; window.turnstile = {getResponse: () => token};
            addEventListener('message', () => { token = 'fixture-token'; });</script>'''
            headers.append(cdp.fetch.HeaderEntry("Content-Type", "text/html"))
        await page.send(cdp.fetch.fulfill_request(event.request_id, status, response_headers=headers,
            body=base64.b64encode(body.encode()).decode()))

    session = await verify_monochrome(MONOCHROME_CHALLENGE, allowed_request_handler=monochrome)
    assert session["session"] == "fixture-session-0123456789" and session["expires"] > time.time()
    print("Chromium fixture Monochrome check, click, session capture and cleanup passed")


asyncio.run(asyncio.wait_for(main(), 80))
