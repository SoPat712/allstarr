# Session verifier

This is the session helper. It's on by default, and its whole job is to get past two Cloudflare Turnstile checks
for Allstarr in a real Chromium, clicking the checkbox when Cloudflare shows one:

- **Mornye (SpotiFLAC) extensions.** It opens the approved `api.zarz.moe` session challenge. The challenge page makes
  its own verification request, and the helper hands that request's grant back to Allstarr as a callback. Allstarr
  exchanges it using the existing installation identity and saves the session it gets in encrypted storage.
- **Monochrome.** It opens Monochrome's own challenge page, `https://monochrome.st/challenge`. Once the widget has a
  token, it makes the same request Monochrome's web player makes, `POST https://apiv2.monochrome.st/session` with
  that token, and returns the `session` and `expires` from that exact response. The token never leaves the page.
  Monochrome needs no account, so Allstarr keeps one playback session for the whole server, encrypted like any other
  shared secret, and adds it to stream requests as `?s=`, the way the web player does. A session lasts about 12
  hours.

`docker compose up -d` downloads and starts it with Allstarr, and Allstarr reaches it at
`http://session-verifier:8000`. If you'd rather not run it, turn it off with these two lines in `.env`, then run
`docker compose up -d`. Your saved connections stay, and sign-ins go back to verifying by hand:

```bash
SESSION_VERIFIER_INSTANCES=0
SESSION_VERIFIER_URL=
```

In a clone of the repository, `./allstarr.sh disable sessions` writes both lines and `./allstarr.sh enable sessions`
removes them again. Other deployments can set `Extensions__SessionVerification__BaseUrl` to the helper's private
address.

## The image

Every Allstarr release publishes `ghcr.io/sopat712/allstarr-session-verifier` for amd64 and arm64 under Allstarr's own
version, so the Compose file of a release always names a helper from that same release. If the helper didn't change
between two releases, their images share their layers and you download next to nothing. Chromium comes from Debian,
and the first release of each month picks up Debian's current one.

To run your own changes, `./tools/develop.sh up` in source mode builds the helper from this folder, together with
Allstarr. See [source development](../../docs/operations/deployment-profiles.md#source-development).

## When it runs

For extensions, Allstarr queues a verification when an extension is turned on, when a saved sign-in has expired or
its renewal runs out within the next hour, and when an administrator chooses **Sign in**. It also queues one at once
when the service refuses a sign-in before its expiry, for example a download that answers **Verification required**:
the service can drop a sign-in early, so the expiry it gave isn't trusted once a request has been refused. Refusals
ask at most once a minute per connection however many songs fail together, and nothing new is queued while a
verification is waiting or running, or while earlier failed ones for the same sign-in are backing off. Until the
sign-in works again the source is paused for five minutes (its next passing check ends the pause sooner), so search
and playback use your other sources' copies. A download refused this way waits for that verification while the play
still has time, and is tried once more if it succeeds. The extension's page only
offers the verification page by hand after the helper couldn't finish, or when the helper is off. The work is a
durable job tied to the exact package and connection revision, with three attempts five minutes apart. After a
restart, Allstarr checks the connection again. Signing out, removing the extension, or changing the account or the
package throws away a result that's still on its way, and so does cancelling. Activity shows how it went, and **Sign
in** is still there if the helper can't get through.

Monochrome uses the same job (Activity calls it **Verify source sign-in**), with the same three attempts and
five-minute delays. Allstarr queues it while Monochrome is on and has no session, or one that ends within the hour
(the renewal check runs every 15 minutes), and when a stream answers `SESSION_REQUIRED`, which is also what happens
when you press **Test** on Monochrome's page. There's at most one check every five minutes. After a failed one, or a
session that gets refused soon after the helper fetched it, the next waits longer each time, so a check that can't
work doesn't keep opening a browser. If the helper is off, Monochrome's page keeps saying **Needs a browser check** and your other
sources play its songs.

## What it can and can't touch

The container has no published port, no durable volume, no provider credentials, no application data mount and no
Docker socket. It runs as an unprivileged user with a read-only root filesystem and capped memory and process
counts. Chromium uses a temporary profile and an internal virtual display; its sandbox is turned off inside this
locked-down container. The browser may only reach `api.zarz.moe` and `challenges.cloudflare.com` for extensions, and
`monochrome.st`, `apiv2.monochrome.st` and `challenges.cloudflare.com` for Monochrome. Everything else a page asks
for (analytics, for example) is blocked. The helper only accepts a `grant` from the exact challenge verification
endpoint or from the finished sign-in link on the challenge page itself, or a session from Monochrome's exact session endpoint. Tokens, sessions, cookies, profiles and raw
responses are never saved or logged. If the browser stalls, a deadline in the parent process kills its whole process
group.

The extension flow follows the browser-based session flow in
[SpotiFLAC-Module-Version](https://github.com/BartolomeoRusso9/SpotiFLAC-Module-Version/blob/d2b82a50771afb1342a9df407898deaf700269d7/SpotiFLAC/core/signed_session_mobile.py).
The Monochrome flow follows its web player's
[playback-session.js](https://github.com/monochrome-music/monochrome/blob/main/js/playback-session.js) and
[challenge page](https://github.com/monochrome-music/monochrome/blob/main/public/challenge.html). The image pins
`nodriver` and its dependencies in `uv.lock`. It doesn't load SpotiFLAC extensions or run a second music provider
runtime.

## Tests

The contract tests need no provider credentials:

```bash
PYTHONPATH=sidecars/session-verifier python3 -m unittest discover -s sidecars/session-verifier/tests -v
```

From this folder, `python3 -m unittest discover -s tests -v` does the same. The separate `tools/smoke_browser.py`
fixture runs both flows in real Chromium inside the image against made-up pages, without opening a provider page.
