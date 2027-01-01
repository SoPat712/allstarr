# Security policy

Allstarr sits in front of your media server and holds a household's provider credentials, session cookies and listening data. If you find anything that could expose those, please report it privately, so I can fix it before the details are public.

## Reporting a vulnerability

Please don't open a public issue, discussion or pull request for a security problem.

- **Preferred:** GitHub's private vulnerability reporting. Open the repository's **Security** tab and choose **Report a vulnerability**. The report stays private between you and me, and I can prepare a fix and an advisory right there.
- **Email:** if you can't use GitHub, write to `allstarr@joshpatra.me`.

A useful report has:

- the Allstarr version (shown on the dashboard's Settings page, or the image tag you run) and the media server type (Jellyfin, or Subsonic/OpenSubsonic) and version;
- how Allstarr is deployed (Docker image, Compose profiles in use, a reverse proxy in front or not);
- the steps to reproduce and what an attacker gains;
- logs or requests that show the problem, with tokens, passwords, cookies, signed media links, server addresses and user ids removed or replaced with made-up values.

I'll acknowledge your report as soon as I can, usually within a week. To be honest, Allstarr is maintained by one person (me) in my spare time, so a fix can take longer than that. I'll keep you posted, and credit you in the advisory unless you'd rather I didn't.

## Supported versions

| Version | Security fixes |
| --- | --- |
| 3.0.x | Yes, in the newest release. Upgrade to it before reporting if you can. |
| 2.0.x and older | No. Version 3 replaces them, and the upgrade keeps your setup. |

## Scope

In scope:

- the Allstarr server in this repository: its Jellyfin and Subsonic/OpenSubsonic protocol surfaces, its own client API, the dashboard and its admin APIs;
- credential, token and cookie handling, the encryption of stored provider credentials, and anything that lets one household member read or use another member's accounts, history or library access;
- reading or writing files outside the folders Allstarr owns, including the media server's library;
- extension installation, verification and permissions;
- the services in `sidecars/` (the sign-in helper and the optional Apple download gateway);
- the published images at `ghcr.io/sopat712/allstarr` and the Compose files in this repository.

Out of scope:

- vulnerabilities in Jellyfin, Navidrome or another media server, or in a streaming service itself; report those to their projects;
- community extensions that are not part of this repository; report those to their authors;
- problems that need an attacker who is already an Allstarr or media-server administrator, or who already controls the host or its Docker daemon;
- a deployment exposed to the internet without TLS, or with its secrets shared, by the operator's choice;
- missing hardening with no practical attack, and reports produced only by an automated scanner without a demonstrated impact.

When in doubt, please report it privately anyway. I'd much rather get a report that turns out to be nothing than miss a real one!
