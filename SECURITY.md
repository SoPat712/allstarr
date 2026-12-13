# Security policy

Allstarr sits in front of a media server and holds provider credentials, session cookies and listening data for a household. Please report anything that could expose those privately, so it can be fixed before the details are public.

## Reporting a vulnerability

Do not open a public issue, discussion or pull request for a security problem.

- **Preferred:** use GitHub's private vulnerability reporting: open the repository's **Security** tab and choose **Report a vulnerability**. The report stays private between you and the maintainer, and a fix and advisory can be prepared there.
- **Email:** if you can't use GitHub, write to `allstarr@joshpatra.me`.

A useful report includes:

- the Allstarr version (shown on the dashboard's Settings page, or the image tag you run) and the media server type (Jellyfin, or Subsonic/OpenSubsonic) and version;
- how Allstarr is deployed (Docker image, Compose profiles in use, a reverse proxy in front or not);
- the steps to reproduce and what an attacker gains;
- logs or requests that show the problem, with tokens, passwords, cookies, signed media links, server addresses and user ids removed or replaced with made-up values.

Reports are acknowledged as soon as possible, usually within a week. Allstarr is maintained by one person in spare time, so a fix can take longer; you'll be kept informed, and credited in the advisory unless you prefer not to be.

## Supported versions

| Version | Security fixes |
| --- | --- |
| 3.0 betas | Yes, in the newest beta. Upgrade to it before reporting if you can. |
| 2.0.x | Yes, until 3.0 is released as stable. |
| Older | No. |

## Scope

In scope:

- the Allstarr server in this repository: its Jellyfin and Subsonic/OpenSubsonic protocol surfaces, its own client API, the dashboard and its admin APIs;
- credential, token and cookie handling, the encryption of stored provider credentials, and anything that lets one household member read or use another member's accounts, history or library access;
- reading or writing files outside the folders Allstarr owns, including the media server's library;
- extension installation, verification and permissions;
- the optional services in `sidecars/` (the Apple download gateway and the sign-in helper);
- the published images at `ghcr.io/sopat712/allstarr` and the Compose files in this repository.

Out of scope:

- vulnerabilities in Jellyfin, Navidrome or another media server, or in a streaming service itself; report those to their projects;
- community extensions that are not part of this repository; report those to their authors;
- problems that need an attacker who is already an Allstarr or media-server administrator, or who already controls the host or its Docker daemon;
- a deployment exposed to the internet without TLS, or with its secrets shared, by the operator's choice;
- missing hardening with no practical attack, and reports produced only by an automated scanner without a demonstrated impact.

When in doubt, report it privately anyway.
