# Session verifier

This service, on by default, passes two Cloudflare Turnstile checks for Allstarr in
Chromium, clicking the checkbox when Cloudflare shows one:

- **Mornye (SpotiFLAC) extensions.** It opens the approved `api.zarz.moe` session
  challenge. The challenge page performs its own verification request, and the
  service returns that request's grant as a callback to Allstarr, which exchanges
  it using the existing installation identity and saves the resulting session in
  encrypted storage.
- **Monochrome.** It opens Monochrome's own challenge page,
  `https://monochrome.st/challenge`. Once the widget has a token, it makes the
  same request Monochrome's web player makes, `POST https://apiv2.monochrome.st/session`
  with that token, and returns the `session` and `expires` from that exact
  response. The token never leaves the page. Monochrome needs no account, so
  Allstarr keeps one playback session for the whole server, encrypted like any
  other shared secret, and adds it to stream requests as `?s=`, the way the web
  player does. A session lasts about 12 hours.

`docker compose up -d` builds and starts it with Allstarr, and Allstarr reaches
it at `http://session-verifier:8000`. `./allstarr.sh up` and `update` rebuild it.
If you'd rather not run it, turning it off keeps saved connections and goes back to
manual verification:

```bash
./allstarr.sh disable sessions
```

That writes `SESSION_VERIFIER_INSTANCES=0` and an empty `SESSION_VERIFIER_URL=`
into `.env`; you'll need to set both yourself when you run Compose by hand.
`./allstarr.sh enable sessions` removes them again. Other deployments can set
`Extensions__SessionVerification__BaseUrl` to the private service address.

Allstarr queues verification when an extension is turned on, when a saved
sign-in has expired or its renewal is capped within the next hour, and when an
administrator chooses **Sign in** or **Reconnect**. The extension's page offers
the verification page by hand only after the helper could not complete it, or
when the helper is off. Work is
durable, bound to the exact package and connection revision, and limited to
three attempts with five-minute retry delays. Restart recovery rechecks the
connection. Sign-out, removal, account changes, package changes, and cancellation
discard an in-flight result. Activity shows the outcome; **Reconnect** remains
available if the service cannot complete verification.

Monochrome uses the same job (Activity calls it **Verify source sign-in**), with the
same three attempts and five-minute delays. Allstarr queues it while Monochrome is
on and has no session or one that ends within the hour (the renewal check runs
every 15 minutes), and when a stream answers `SESSION_REQUIRED`, which also happens
when you press **Test** on Monochrome's page. Refused streams queue at most one
check every five minutes, and a session refused soon after the helper got it
waits longer each time, so a check that can't work doesn't keep opening a browser.
If the helper is off, Monochrome's page keeps saying **Needs a browser check** and
your other sources play its songs.

The container has no published port, durable volume, provider credentials,
application data mount, or Docker socket. It runs as an unprivileged user with a
read-only root filesystem and bounded memory/process counts. Chromium uses a
temporary profile and an internal virtual display; its sandbox is disabled
inside this restricted container. Browser requests are limited to
`api.zarz.moe` and `challenges.cloudflare.com` for extensions, and to
`monochrome.st`, `apiv2.monochrome.st` and `challenges.cloudflare.com` for
Monochrome; everything else a page asks for (analytics, for example) is blocked.
Only a `grant` from the exact challenge verification endpoint, or a session from
Monochrome's exact session endpoint, is accepted. Tokens, sessions, cookies,
profiles, and raw responses are neither persisted nor logged. A parent process deadline kills the
browser process group if it stalls.

The extension protocol follows the browser-based session flow in
[SpotiFLAC-Module-Version](https://github.com/BartolomeoRusso9/SpotiFLAC-Module-Version/blob/main/SpotiFLAC/core/signed_session_mobile.py).
The Monochrome flow follows its web player's
[playback-session.js](https://github.com/monochrome-music/monochrome/blob/main/js/playback-session.js)
and [challenge page](https://github.com/monochrome-music/monochrome/blob/main/public/challenge.html).
The image pins `nodriver` and its dependencies in `uv.lock`; it does not load
SpotiFLAC extensions or run a second music provider runtime.

Run deterministic contracts without provider credentials:

```bash
PYTHONPATH=sidecars/session-verifier python3 -m unittest discover -s sidecars/session-verifier/tests -v
```

From this directory, use `python3 -m unittest discover -s tests -v`. The separate
`tools/smoke_browser.py` fixture runs both flows in real Chromium inside the image
against made-up pages, without opening a provider page.
