<p align="center">
  <img src="website/assets/logo.svg" alt="" width="96" height="96">
</p>

<h1 align="center">Allstarr</h1>

<p align="center"><strong>Your streaming service, on your terms</strong><br>
A self-hosted streaming service on top of your Jellyfin or Subsonic/OpenSubsonic server.</p>

<p align="center">
  <a href="https://github.com/SoPat712/allstarr/actions/workflows/ci.yml"><img src="https://github.com/SoPat712/allstarr/actions/workflows/ci.yml/badge.svg" alt="CI status"></a>
  <a href="https://github.com/SoPat712/allstarr/releases"><img src="https://img.shields.io/github/v/release/SoPat712/allstarr?include_prereleases&amp;sort=semver&amp;label=release" alt="Latest release"></a>
  <a href="https://github.com/SoPat712/allstarr/pkgs/container/allstarr"><img src="https://img.shields.io/badge/docker-ghcr.io%2Fsopat712%2Fallstarr-blue" alt="Docker image"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-GPL--3.0-green" alt="License: GPL-3.0"></a>
</p>

<p align="center">
  <a href="https://projects.joshpatra.me/allstarr/">Website</a> ·
  <a href="#quick-start">Quick start</a> ·
  <a href="docs/README.md">Documentation</a> ·
  <a href="PRIVACY.md">Privacy</a> ·
  <a href="SECURITY.md">Security</a>
</p>

<p align="center">
  <picture>
    <source srcset="website/assets/screens/home-dark.webp" media="(prefers-color-scheme: dark)">
    <img src="website/assets/screens/home-light.webp" alt="The Allstarr dashboard's Home page: two listeners playing songs, one from their own library and one from a streaming service, above cards for the library, matches, sources, storage, background work and backups." width="900">
  </picture>
</p>

Allstarr is a self-hosted music gateway that sits between your music apps and your Jellyfin or Subsonic/OpenSubsonic server. You point your apps at Allstarr instead of the media server, and your own library keeps working just like before. On top of that, Allstarr adds the music services you connect: their playlists, mixes, lyrics, scrobbling and listening history. You get to keep the apps you already use, and everything stays on your own server.

> **Beta:** version 3 is in public beta, and `3.0.0-beta.21` is meant for testing. Please back up before you upgrade, and never run two Allstarr versions against the same data or media folders. The default branch, `main`, still holds version 2; the version 3 beta lives on the `beta` branch. Already running version 2? Keep your Compose file and read [upgrading from version 2](#upgrading-from-version-2) instead of the quick start.

## What you get

- **One search for your library and your services.** Connect Spotify, Deezer, Qobuz or Apple Music with your own accounts, or install extensions, and every app gets results from your library and from the services that can play them, all together.
- **Your own copy first.** Every song gets matched to your library and to the services that have it. If you own a song, it plays from your library. The evidence behind every match is there for you to review, and to correct if Allstarr got it wrong.
- **Playlists from anywhere.** Import a playlist from a service or a public link once, or keep it in sync. You can keep downloaded copies of its songs too, if you like.
- **Mixes and new releases.** Mixes made for you from your own listening, mood mixes, new music from artists you follow, and a Recap of your plays.
- **Lyrics, scrobbling and history.** Lyrics from a bunch of sources, word-timed lyrics included. Your plays go to Last.fm and ListenBrainz, and they stay in your own history too.
- **A dashboard for the household.** Everyone signs in with their media-server account, and each listener picks the services they want to use. Imports, matching and downloads run as jobs you can follow in **Activity**.

<table>
  <tr>
    <td width="50%"><picture><source srcset="website/assets/screens/playlists-dark.webp" media="(prefers-color-scheme: dark)"><img src="website/assets/screens/playlists-light.webp" alt="Library, Playlists: imported playlists from several services, each showing how many of its songs come from your own library."></picture><br><sub><b>Playlists</b> from your services, kept in sync.</sub></td>
    <td width="50%"><picture><source srcset="website/assets/screens/for-you-dark.webp" media="(prefers-color-scheme: dark)"><img src="website/assets/screens/for-you-light.webp" alt="For you: shelves of mixes made from the listener's own listening, and mood mixes."></picture><br><sub><b>For you</b>: mixes made from your own listening.</sub></td>
  </tr>
  <tr>
    <td width="50%"><picture><source srcset="website/assets/screens/matches-dark.webp" media="(prefers-color-scheme: dark)"><img src="website/assets/screens/matches-light.webp" alt="Library, Matches: a song compared with a live version and a copy in the library."></picture><br><sub><b>Matches</b>: review how each song plays.</sub></td>
    <td width="50%"><picture><source srcset="website/assets/screens/sources-dark.webp" media="(prefers-color-scheme: dark)"><img src="website/assets/screens/sources-light.webp" alt="Sources: services and extensions, each with its status."></picture><br><sub><b>Sources</b>: the services you choose, and their health.</sub></td>
  </tr>
</table>

Don't worry, the listeners and playlists in these pictures are made up. There are more on the [website](https://projects.joshpatra.me/allstarr/#screenshots).

## How it fits

```text
music apps ──► Allstarr (port 5274) ──► Jellyfin or Subsonic server
                    │
                    └──► music services, lyrics, scrobbling

dashboard: http://localhost:5275
```

Each installation fronts one server type, Jellyfin or Subsonic, and serves one household. Every music service is optional: with none connected, your apps behave just like they do against the media server. Allstarr isn't trying to replace Jellyfin, Navidrome or any other media server.

Allstarr keeps its database, encryption key ring and the music it saves in one data folder, and it treats your media server's files as read-only, unless you turn on saving chosen lyrics to them, approve lyrics for a song that has none, or replace a song with another version yourself. Third-party extensions only get installed after their checksum is verified, and only run after you've reviewed their permissions.

## Requirements

- Docker with the Compose plugin, on a 64-bit x86 or ARM host. Allstarr is about 250 MB to download and its sign-in helper about 320 MB. Together they take about 2 GB of disk.
- 2 GB of free memory is a comfortable start. A new install uses about 400 MB, and a large library with a few listeners takes between 1 and 2 GB. Any 64-bit processor from the last ten years will do: Allstarr is mostly idle, and busiest while it reads your library for the first time.
- A Jellyfin server, or a Subsonic or OpenSubsonic server such as Navidrome, with an administrator account. Allstarr is built for Jellyfin 12. Jellyfin 10.11 still works for now, but its support will end soon ([supported versions](docs/operations/jellyfin-music-surface-v12.md#supported-jellyfin-versions)).
- A private network, VPN or authenticated proxy. Allstarr holds access to your media server and your service accounts, so PLEASE don't expose it directly to the internet.

## Quick start

Make a folder, download one file and start it:

```bash
mkdir allstarr
cd allstarr
curl -fLO https://raw.githubusercontent.com/SoPat712/allstarr/beta/docker-compose.yml
docker compose up -d
```

That's the whole install. There's nothing to clone, build or edit first, and you don't need a `.env` file. If you don't have `curl`, save [docker-compose.yml](https://raw.githubusercontent.com/SoPat712/allstarr/beta/docker-compose.yml) into the folder from your browser instead.

No media server yet? [Start from nothing](docs/operations/deployment-profiles.md#start-from-nothing) sets up a new Jellyfin or Navidrome along with Allstarr.

Compose starts Allstarr and its extension sign-in helper. The first start downloads both, so give it a few minutes. When `docker compose ps` says `healthy` for them, you're good to go. Allstarr keeps its data in `./data`, next to the Compose file, so please make the folder on a local disk and not on a network share. On Windows that means a folder inside WSL, not one on `C:`.

Then open the dashboard at `http://localhost:5275`. It only listens on the host's loopback address, so on a headless server, open an SSH tunnel from your own computer first and then browse to `http://localhost:5275`:

```bash
ssh -L 5275:127.0.0.1:5275 you@your-server
```

If you'd rather open the dashboard from other machines on your network, see [private dashboard access](docs/operations/webui-access.md).

**About the download link:** it's the version 3 beta, from the `beta` branch. GitHub's latest release and the default branch, `main`, are both still version 2, so don't use those for version 3 yet. Once 3.0.0 is out as a stable release, the link to use is `https://github.com/SoPat712/allstarr/releases/latest/download/docker-compose.yml`. If you'd rather have one exact version, version 3 releases from `3.0.0-beta.16` on have their own `docker-compose.yml` attached on the [releases page](https://github.com/SoPat712/allstarr/releases).

## First-run setup

1. **Connect your media server.** Choose Jellyfin or Subsonic and enter an address that works from inside the container. Heads up: `localhost` inside the container means Allstarr itself, so for a server on the same host, use `http://host.docker.internal:8096` for Jellyfin or `http://host.docker.internal:4533` for Navidrome. Setup also looks for Jellyfin or Navidrome servers it can reach and offers them, so you can just pick one instead of typing. Sign in with a media-server administrator account. On Jellyfin, leave **Let Allstarr tell Jellyfin when it adds songs** on (it's on by default) so Allstarr can index your library and keep playlists in sync; you can change it later in **Settings → People and sign-in**. On Subsonic, leave **Allow Subsonic access** on (also the default) so Allstarr can index your library. A Subsonic server only answers to a password, so Allstarr keeps that account's password, encrypted. Allstarr then checks the account, saves the connection and restarts, and it keeps no other password. Until that's done, music apps that connect are told Allstarr isn't set up yet.
2. **Follow the setup guide.** It has three steps: your media server (already done by now), where songs you don't own should come from, and your music apps. You can skip the last two and come back any time from **Settings → Setup guide**. Everything else, such as sound quality, playlists and lyrics, has defaults you can change later in **Settings**. Everyone signs in with their usual media-server account, and administrators come from the media server.
3. **Connect services.** The guide's **Choose your sources** step gets you started. For more, choose **Connect account** in **Sources → Accounts**, or open a service in **Sources → Services**. Extensions go in with **Sources → Services → Add extension**. An account is either Shared (**Everyone in the household** can use it) or Personal (**Only you**, one listener's). Listeners can connect their own accounts unless an administrator turns that off in **Settings → Music sources**, which is also where the source order for search, downloads, streaming, playlists and lyrics lives.
4. **Connect your music apps.** The guide's last step shows what to type into an app. If you opened the dashboard at your server's own address, it also suggests the **Music-client address** your listeners will use, for example `http://192.0.2.10:5274`, and **Use this address** saves it. Behind a reverse proxy, enter your HTTPS address instead. You'll find the same card in **Settings → Apps**. Apps built for Allstarr's own client API also need **Apps built for Allstarr** turned on there; it's off by default.

The [user guide](docs/user-guide.md) goes through the dashboard in a lot more detail.

## Connect music apps

Point your app at Allstarr's address, `http://<allstarr-host>:5274`, instead of your media server, and sign in with your usual media-server username and password. In the app, pick the Jellyfin or Subsonic option, whichever matches your server.

The dashboard shows the address and your username under **Connect a music app** in your settings. [Connect a music app](docs/operations/connect-apps.md) has the steps for each of these apps, and says how far each one has been checked:

- Jellyfin: Finer Player, Musiver, Feishin, Finamp and Symfonium.
- Subsonic: Feishin, Tempo and Symfonium.

[Songbird](https://github.com/SoPat712/songbird) is the app I'm building to go with Allstarr, for iPhone, iPad, Apple Watch and CarPlay. It uses Allstarr's own [client API](docs/api/README.md), so mixes, word-by-word lyrics and adding songs to your library are part of the app. It's still in development and not on the App Store yet, but you can build it from source today.

Not every app behaves perfectly, so [client compatibility](docs/operations/client-compatibility.md) lists the known limits. When something's off, listeners can tell their administrator from **Report a problem**.

## If something doesn't work

These are the usual first-run problems. [Troubleshooting](docs/operations/troubleshooting.md) covers them and more, and the [FAQ](docs/operations/faq.md) answers the common questions:

- **Setup can't reach the media server.** The address is used from inside the container, so `localhost` won't work. See [setup can't reach the media server](docs/operations/troubleshooting.md#setup-cant-reach-the-media-server).
- **The dashboard doesn't open from another computer.** It listens only on the host's loopback address until you open it. See [the dashboard doesn't open](docs/operations/troubleshooting.md#the-dashboard-doesnt-open).
- **Music apps can't sign in.** Apps use port 5274 and the server type this Allstarr fronts. See [music apps can't connect](docs/operations/troubleshooting.md#music-apps-cant-connect-or-sign-in).
- **Your own songs don't show in playlists.** The library index needs saved media-server access, and time to read a large library. See [your own songs don't show](docs/operations/troubleshooting.md#your-own-songs-dont-show-in-playlists-and-matches).

## Optional extras

- **Apple Music playback and downloads.** Upload a legally obtained Apple Music APK or APKM in **Sources → Services → All → Apple Music** (**Sign in to Apple Music → Advanced setup**), then run `./allstarr.sh enable apple`. This is the one extra that needs a clone of this repository, because it's built on your machine: Allstarr doesn't distribute any Apple code. See [Apple download provider](docs/operations/apple-download-provider.md).
- **Automatic extension sign-in renewal.** A small Chromium service, on by default, completes the sign-in check that `api.zarz.moe` extensions ask for, so their sign-ins renew by themselves. It also passes Monochrome's browser check so Monochrome can play. Two lines in `.env` [turn it off](docs/operations/deployment-profiles.md#extension-sign-in-helper). See [session verifier](sidecars/session-verifier/README.md).
- **Adding songs to your Jellyfin library.** Mount your music folder into the container at the same path Jellyfin uses, then choose it in **Settings → Library → Where added songs go**. See [storage operations](docs/operations/storage.md).
- **Mixes from sound.** Connect AudioMuse in **Settings → Mixes and discovery**. See [AudioMuse](docs/operations/audiomuse.md).
- **Alerts.** **Settings → Alerts** can send problems and chosen good news to ntfy, Discord, Telegram, Gotify, Apprise or a webhook. See [alerts and notifications](docs/operations/notifications.md).
- **HTTPS, remote apps and single sign-on.** See [HTTPS, private dashboard access and SSO](docs/operations/webui-access.md).

## Update and back up

Always back up first! **Settings → Backups** makes verified backups of your settings, accounts and history, and can restore them too. Those backups don't include music files, though. For a complete copy, stop Allstarr and copy the whole data folder:

```bash
docker compose stop allstarr
sudo cp -a ./data ../allstarr-data-backup
docker compose up -d --no-deps allstarr
```

On Linux the `sudo` matters: only root can read the encryption key, and a copy without it can't open your saved accounts. With Docker Desktop on a Mac you can leave it out.

**Did you upgrade from version 2?** Then don't download a new Compose file: you keep your own, and change the image in your override file. See [upgrade from version 2](docs/operations/deployment-profiles.md#upgrade-from-version-2).

For everyone else: have a look at the [release notes](https://github.com/SoPat712/allstarr/releases), then update in the folder with your Compose file:

```bash
curl -fLO https://raw.githubusercontent.com/SoPat712/allstarr/beta/docker-compose.yml
docker compose up -d
```

The new Compose file names the newest beta's images, and `docker compose up -d` downloads them and restarts Allstarr. It replaces the old file, so I'd keep your own changes in `.env` or a `docker-compose.override.yml`. To stay on the version you have, just don't download a newer file.

- **Did you clone the repository?** Your folder keeps working, so there's no need to reinstall. Run `git pull`, then `docker compose up -d`, or `./allstarr.sh update` if you use the Apple extra.
- **Is there an `ALLSTARR_IMAGE` line in your `.env`?** It wins over the Compose file and keeps you on that version. The example file used to have one, so remove it if you want updates.

[Storage operations](docs/operations/storage.md) covers restore and rollback.

## Deployment settings

Most settings live in the dashboard. A few values are needed before Allstarr even starts, and those go in an optional `.env` file next to `docker-compose.yml`. You only need the lines you want to change; [`.env.example`](.env.example) shows the common ones. After a change, run `docker compose up -d`.

| Variable | Default | Purpose |
| --- | --- | --- |
| `ALLSTARR_IMAGE` | `ghcr.io/sopat712/allstarr:3.0.0-beta.21` | Image to run. Leave it out to follow the Compose file. |
| `ALLSTARR_DATA_PATH` | `./data` | Host folder or named volume for the data folder. |
| `PROXY_BIND_ADDRESS`, `PROXY_PORT` | `0.0.0.0`, `5274` | Where music apps connect. |
| `ADMIN_BIND_ADDRESS`, `ADMIN_PORT` | `127.0.0.1`, `5275` | Where the dashboard listens on the host. |
| `ADMIN_BIND_ANY_IP`, `ADMIN_TRUSTED_SUBNETS` | `false`, empty | Allow the dashboard from other machines on the networks you list. |
| `ADMIN_BASE_PATH` | empty | Serve the dashboard under a path such as `/allstarr` behind a reverse proxy. |
| `BACKEND_TYPE`, `JELLYFIN_URL`, `SUBSONIC_URL` | `Jellyfin`, empty, empty | Optional first-run defaults. The connection saved in the dashboard wins. |
| `SESSION_VERIFIER_URL` | `http://session-verifier:8000` | Address of the sign-in renewal service. Empty, together with `SESSION_VERIFIER_INSTANCES=0`, turns it off. |

Everything else is in [configuration](docs/operations/configuration.md).

## Documentation

| Need | Start here |
| --- | --- |
| Use the dashboard | [User guide](docs/user-guide.md) |
| Configure Allstarr | [Configuration](docs/operations/configuration.md) |
| Install, update and add optional services | [Deployment profiles](docs/operations/deployment-profiles.md) |
| Fix a problem | [Troubleshooting](docs/operations/troubleshooting.md) |
| Get a quick answer | [FAQ](docs/operations/faq.md) |
| Back up, restore or move | [Storage operations](docs/operations/storage.md) |
| Use HTTPS, remote access or SSO | [HTTPS, private dashboard access and SSO](docs/operations/webui-access.md) |
| Connect a music app | [Connect a music app](docs/operations/connect-apps.md) and [client compatibility](docs/operations/client-compatibility.md) |
| Set up lyrics | [Lyrics sources](docs/operations/lyrics.md) |
| Fix scrobbling | [Scrobble delivery and recovery](docs/operations/scrobbling.md) |
| Build an app | [Client API](docs/api/README.md) |
| Build an extension | [Extension SDK](docs/extensions/sdk-v1.md) |

The full index is in [docs/README.md](docs/README.md).

## Upgrading from version 2

Good news: you don't have to change your Compose file. Keep it, your `.env` and your folders as they are, back up, and start the new image. On its first start, version 3 imports your old settings by itself before it opens its ports, then restarts once, so your music apps keep working without anyone having to open the dashboard. On a Subsonic server, anything that belongs to one listener (personal Last.fm and ListenBrainz accounts, Spotify playlists and kept songs) waits for an administrator. When that happens, or when the container log says the import was left for you, sign in to the dashboard as a media-server administrator and import from the setup guide's **Review previous settings** step. Version 3 doesn't change any version 2 file, so if you want to go back, just start the old image again.

The steps, what comes across, what happens to your playlists, and how to go back are in [upgrade from version 2](docs/operations/deployment-profiles.md#upgrade-from-version-2). The import itself is explained in [legacy `.env` import](docs/operations/legacy-env-import.md).

## Privacy and security

Allstarr runs on your own server, and the project collects nothing from it: no telemetry and no analytics. Once a day it asks GitHub whether a newer version is out, without saying anything about your server, and you can turn that off. The [privacy policy](PRIVACY.md) explains what stays on your server and what each connected service receives. If you find a security problem, please report it privately, as the [security policy](SECURITY.md) describes.

## Contributing

Contributions are welcome! [CONTRIBUTING.md](CONTRIBUTING.md) covers building from source, tests and the code layout.

## Credits

Allstarr grew out of [Octo-Fiesta](https://github.com/V1ck3s/octo-fiesta) by V1ck3s, a Subsonic proxy that added Deezer and Qobuz, by way of bransoned's fork, [octo-fiestarr](https://github.com/bransoned/octo-fiestarr). Thank you to both, and to everyone who has sent fixes, including phyzical and maun200!

It also stands on the work of a lot of open projects and services:

- [Jellyfin](https://jellyfin.org), [Navidrome](https://www.navidrome.org) and the [OpenSubsonic](https://opensubsonic.netlify.app) API, the servers and protocol Allstarr fronts.
- [MusicBrainz](https://musicbrainz.org) and [ListenBrainz](https://listenbrainz.org), run by the MetaBrainz Foundation, for song identity, tags, similar songs and scrobbling, and [Last.fm](https://www.last.fm) for scrobbling and recommendations.
- [LRCLIB](https://lrclib.net), [LyricsPlus](https://github.com/ibratabian17/LyricsPlus) and the other [lyrics sources](docs/operations/lyrics.md) for synced and word-timed lyrics.
- [hifi-api](https://github.com/binimum/hifi-api), [SpotiFLAC-Mobile](https://github.com/zarzet/SpotiFLAC-Mobile) and [QQMusicDecoder](https://github.com/WXRIW/QQMusicDecoder), whose code Allstarr adapts, and [gamdl](https://github.com/glomatico/gamdl) and [wrapper-v2](https://github.com/glomatico/wrapper-v2) behind the optional Apple downloads.
- [AudioMuse-AI](https://github.com/NeptuneHub/AudioMuse-AI) for mixes from sound, and [Jellyfin Spotify Import](https://github.com/Viperinius/jellyfin-plugin-spotify-import), [Multi-Scrobbler](https://github.com/FoxxMD/multi-scrobbler) and [Music Assistant](https://github.com/music-assistant/server), which showed how playlist import, scrobble delivery and multi-source libraries can work.
- [.NET](https://dotnet.microsoft.com), [Svelte](https://svelte.dev), [Bits UI](https://bits-ui.com), [Tailwind CSS](https://tailwindcss.com), [Lucide](https://lucide.dev), [FFmpeg](https://ffmpeg.org), [SQLite](https://sqlite.org) and the Roboto and Inter typefaces.

Every bundled component and its license is listed in [third-party notices](THIRD-PARTY-NOTICES.md). Code adapted from other projects, with its upstream notices, is described in the [reference ledger](docs/architecture/reference-projects.md).

## License

Allstarr is licensed under [GPL-3.0](LICENSE). Third-party components keep their own licenses, listed in
[third-party notices](THIRD-PARTY-NOTICES.md); see the
[upstream reuse notices](docs/architecture/reference-projects.md#deezer-implementation-notice)
for adapted provider code.
