import asyncio
import base64
import contextlib
import json
import logging
import os
import sys
import tempfile
import time

from .protocol import (
    MONOCHROME_CHALLENGE, MONOCHROME_HOSTS, MONOCHROME_SESSION, allowed_resource, callback_with_grant, canonical_resource_url,
    challenge_context, grant_from_page, grant_from_response, is_monochrome_challenge, monochrome_resource, session_from_response,
)


async def close_browser(browser):
    process = getattr(browser, "_process", None)
    try:
        browser.stop()
    finally:
        if process is not None:
            try:
                await asyncio.wait_for(process.communicate(), timeout=5)
            except TimeoutError:
                with contextlib.suppress(ProcessLookupError):
                    process.kill()
                await process.communicate()
        await asyncio.sleep(0)


async def start_browser(profile: str):
    import nodriver

    return await nodriver.start(
        browser_executable_path=os.environ.get("CHROME_PATH", "/usr/bin/chromium"),
        user_data_dir=profile,
        headless=False,
        sandbox=False,
        browser_args=["--disable-dev-shm-usage", "--window-size=1280,900", "--no-first-run"],
    )


def challenge_frames(node):
    if node.node_name == "IFRAME":
        attributes = dict(zip((node.attributes or [])[::2], (node.attributes or [])[1::2]))
        if attributes.get("src", "").startswith("https://challenges.cloudflare.com/"):
            yield node
    for child in [*(node.children or []), *(node.shadow_roots or [])]:
        yield from challenge_frames(child)
    if node.content_document:
        yield from challenge_frames(node.content_document)


async def click_challenge(page):
    """Clicks the first visible Turnstile checkbox on the page, if it shows one."""
    import nodriver
    from nodriver import cdp

    try:
        document = await page.send(cdp.dom.get_document(depth=-1, pierce=True))
        for frame in challenge_frames(document):
            box = await page.send(cdp.dom.get_box_model(node_id=frame.node_id))
            left, top, right, _, _, bottom, *_ = box.border
            if right - left < 40 or bottom - top < 20:
                continue
            x, y = left + 28, (top + bottom) / 2
            await page.send(cdp.input_.dispatch_mouse_event("mouseMoved", x, y))
            await page.send(cdp.input_.dispatch_mouse_event("mousePressed", x, y, button=cdp.input_.MouseButton.LEFT, click_count=1))
            await page.send(cdp.input_.dispatch_mouse_event("mouseReleased", x, y, button=cdp.input_.MouseButton.LEFT, click_count=1))
            break
    except nodriver.core.connection.ProtocolException:
        pass


async def verify(url: str, allowed_request_handler=None) -> str:
    import nodriver
    from nodriver import cdp

    callback, verify_url = challenge_context(url)
    browser = None
    logging.disable(logging.CRITICAL)
    with tempfile.TemporaryDirectory(prefix="session-browser-") as profile:
        try:
            browser = await start_browser(profile)
            page = await browser.get("about:blank")
            result = asyncio.get_running_loop().create_future()
            requests = set()
            answered = False

            async def route(event):
                if allowed_resource(event.request.url):
                    if allowed_request_handler is None:
                        await page.send(cdp.fetch.continue_request(event.request_id))
                    else:
                        await allowed_request_handler(page, event)
                else:
                    await page.send(cdp.fetch.fail_request(event.request_id, cdp.network.ErrorReason.BLOCKED_BY_CLIENT))

            async def response(event):
                nonlocal answered
                if canonical_resource_url(event.response.url) == verify_url and event.response.status == 200:
                    answered = True
                    requests.add(event.request_id)

            async def completed(event):
                if event.request_id not in requests or result.done():
                    return
                requests.discard(event.request_id)
                try:
                    body, encoded = await page.send(cdp.network.get_response_body(event.request_id))
                    if len(body) > 24 * 1024:
                        return
                    if encoded:
                        body = base64.b64decode(body, validate=True).decode("utf-8")
                    grant = grant_from_response(verify_url, verify_url, body)
                    if grant and not result.done():
                        result.set_result(callback_with_grant(callback, grant))
                except (ValueError, TypeError, nodriver.core.connection.ProtocolException):
                    pass

            page.add_handler(cdp.fetch.RequestPaused, route)
            page.add_handler(cdp.network.ResponseReceived, response)
            page.add_handler(cdp.network.LoadingFinished, completed)
            await page.send(cdp.fetch.enable(patterns=[cdp.fetch.RequestPattern(url_pattern="*")]))
            await page.send(cdp.network.enable())
            # Reattaching a tab clears its handlers; retain interception while navigating.
            await page.send(cdp.page.navigate(url))

            for _ in range(3):
                for tick in range(40):
                    if result.done():
                        return result.result()
                    if tick % 2:
                        # Pages that finish verification without a readable response show the sign-in link instead.
                        try:
                            text = await page.evaluate("document.body ? document.body.innerText : ''")
                            grant = grant_from_page(text, callback)
                            if grant:
                                answered = True
                                return callback_with_grant(callback, grant)
                        except (ValueError, TypeError, nodriver.core.connection.ProtocolException):
                            pass
                    if tick in (8, 24) and not answered:
                        await click_challenge(page)
                    await asyncio.sleep(0.5)
                # Reloading after the service answered would start a new challenge and lose the finished one.
                if not answered:
                    await page.send(cdp.page.navigate(url))
            raise TimeoutError("verification_timeout")
        finally:
            if browser is not None:
                await close_browser(browser)


# Runs inside Monochrome's challenge page once its widget has a token, and makes the same session request as
# Monochrome's web player. The token stays in the page; only the session response is read back.
SUBMIT_TOKEN = """(() => {
  const token = window.turnstile && typeof turnstile.getResponse === 'function' ? turnstile.getResponse() : '';
  if (typeof token !== 'string' || !token) return false;
  fetch(%s, {method: 'POST', headers: {'Content-Type': 'application/json'}, body: JSON.stringify({token}),
    cache: 'no-store', redirect: 'error'}).then(response => response.arrayBuffer()).catch(() => {});
  return true;
})()""" % json.dumps(MONOCHROME_SESSION)


async def verify_monochrome(url: str, allowed_request_handler=None) -> dict:
    import nodriver
    from nodriver import cdp

    if not is_monochrome_challenge(url):
        raise ValueError("unsupported_challenge")
    browser = None
    logging.disable(logging.CRITICAL)
    with tempfile.TemporaryDirectory(prefix="session-browser-") as profile:
        try:
            browser = await start_browser(profile)
            page = await browser.get("about:blank")
            result = asyncio.get_running_loop().create_future()
            requests = set()
            submitted = False

            async def route(event):
                if monochrome_resource(event.request.url):
                    if allowed_request_handler is None:
                        await page.send(cdp.fetch.continue_request(event.request_id))
                    else:
                        await allowed_request_handler(page, event)
                else:
                    await page.send(cdp.fetch.fail_request(event.request_id, cdp.network.ErrorReason.BLOCKED_BY_CLIENT))

            async def response(event):
                nonlocal submitted
                if canonical_resource_url(event.response.url, MONOCHROME_HOSTS) != MONOCHROME_SESSION:
                    return
                if event.response.status == 200:
                    requests.add(event.request_id)
                elif event.response.status >= 400:
                    # A refused token is spent; the next round loads a fresh challenge.
                    submitted = False

            async def completed(event):
                if event.request_id not in requests or result.done():
                    return
                requests.discard(event.request_id)
                try:
                    body, encoded = await page.send(cdp.network.get_response_body(event.request_id))
                    if len(body) > 24 * 1024:
                        return
                    if encoded:
                        body = base64.b64decode(body, validate=True).decode("utf-8")
                    session = session_from_response(MONOCHROME_SESSION, body, int(time.time()))
                    if session and not result.done():
                        result.set_result(session)
                except (ValueError, TypeError, nodriver.core.connection.ProtocolException):
                    pass

            page.add_handler(cdp.fetch.RequestPaused, route)
            page.add_handler(cdp.network.ResponseReceived, response)
            page.add_handler(cdp.network.LoadingFinished, completed)
            await page.send(cdp.fetch.enable(patterns=[cdp.fetch.RequestPattern(url_pattern="*")]))
            await page.send(cdp.network.enable())
            await page.send(cdp.page.navigate(MONOCHROME_CHALLENGE))

            for _ in range(3):
                for tick in range(40):
                    if result.done():
                        return result.result()
                    if tick % 2 and not submitted:
                        try:
                            submitted = await page.evaluate(SUBMIT_TOKEN) is True
                        except (ValueError, TypeError, nodriver.core.connection.ProtocolException):
                            pass
                    # The widget stays invisible unless Cloudflare asks for a click.
                    if tick in (8, 24) and not submitted:
                        await click_challenge(page)
                    await asyncio.sleep(0.5)
                if not submitted:
                    await page.send(cdp.page.navigate(MONOCHROME_CHALLENGE))
            raise TimeoutError("verification_timeout")
        finally:
            if browser is not None:
                await close_browser(browser)


async def run(url: str) -> dict:
    if is_monochrome_challenge(url):
        return await verify_monochrome(url)
    return {"callback_url": await verify(url)}


def main():
    try:
        payload = json.loads(sys.stdin.read(16 * 1024 + 1))
        # The browser library may print diagnostics containing challenge material.
        with open(os.devnull, "w") as quiet, contextlib.redirect_stdout(quiet), contextlib.redirect_stderr(quiet):
            output = asyncio.run(asyncio.wait_for(run(payload["verification_url"]), timeout=90))
        print(json.dumps(output))
    except Exception:
        print(json.dumps({"error": "verification_unavailable"}))
        sys.exit(1)


if __name__ == "__main__":
    main()
