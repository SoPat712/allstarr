---
name: Bug Report
about: Report a reproducible problem with Allstarr
title: ""
labels: bug
assignees: SoPat712

---

Before you post, please remove passwords, tokens, API keys, cookies, signed links, server addresses and user or device ids (swap in made-up values if they matter). If it's a security problem, report it privately from the repository's [Security tab](https://github.com/SoPat712/allstarr/security) instead of in an issue.

## What happened

Tell me what went wrong and what you expected to happen instead. If there's an error message, include it exactly as shown.

## Steps to reproduce

Name the screen, app, song or service you used at each step:

1. e.g. In Feishin, search for "Teardrop" by Massive Attack.
2. e.g. Play the first result, which comes from Deezer.
3. e.g. Playback stops after a few seconds and the app shows "Unable to play".

Does it happen every time, sometimes, or only once?

## Deployment

- Allstarr version: [shown on the dashboard's Settings page, or the image tag you run]
- Install type: [Docker Compose from a release / Compose from source / plain `docker run` / local development / other]
- Compose profiles or optional extras enabled: [none / apple / sign-in helper turned off] (`docker compose ps -a` lists the containers)
- Host and architecture: [e.g. Debian 13 on amd64 / Synology on arm64 / Docker Desktop on macOS]
- Reverse proxy in front: [none / Caddy / nginx / Traefik / other]
- Install history: [fresh version 3 install / upgraded from version 2 / updated from an earlier version 3 image]

## Media server

- Type and version: [e.g. Jellyfin 10.11.5 / Navidrome 0.58 / other Subsonic or OpenSubsonic server]

## Where it happens

- Music app and version: [e.g. Feishin 1.0 on macOS / Finamp 0.9 on Android / Symfonium], or the dashboard
- Browser, if it's a dashboard problem: [e.g. Firefox 149 on macOS]
- Service involved, if any: [e.g. Deezer, Spotify, Apple Music, an extension and its version]
- Account scope, if a service is involved: [Personal / Shared / not applicable]
- Activity details, if any: [the job or entry from **Activity**, with its time]

## Logs and diagnostics

For a playback problem, open **Activity → Plays**, choose the play and use **Copy diagnostics**. Heads up: a **Report a problem** from the dashboard stays inside your Allstarr for its administrator and never reaches me, so copy anything useful from it here.

For the server log, run this beside your Compose file soon after it happens and paste the relevant lines (with plain `docker run`, use `docker logs --since 30m <container name>`):

```sh
docker compose logs --since 30m allstarr
```

Please check the output for tokens, addresses and ids before you paste it.

```text

```

## Additional context

Screenshots, what you already tried, or anything else that helps.

## Rendered Compose configuration (optional)

Run `docker compose config` and remove secrets before pasting it.

```yaml

```

## .env (redacted, optional)

```env

```
