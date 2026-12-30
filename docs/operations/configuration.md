# Configuration

Allstarr keeps its settings in its database, and you change them in the dashboard. Only a short list of deployment values is read when the container starts. Passwords, tokens and keys are stored encrypted; [storage operations](storage.md) covers the key ring and backups.

## Deployment values

`.env` is optional. `docker-compose.yml` reads it and passes these values to the container; it doesn't mount `.env` inside the container. Create it next to the Compose file with only the lines you want to change. [`.env.example`](../../.env.example) lists the common ones, and each release has it attached as `example.env`. A version 2 Compose file does mount `.env` at `/app/.env`; version 3 reads the same deployment values from it, and the [upgrade from version 2](deployment-profiles.md#upgrade-from-version-2) works with that file unchanged.

| Variable | Default | Purpose |
| --- | --- | --- |
| `ALLSTARR_IMAGE` | the release named in the Compose file | Application image. Set a tag or digest to stay on one release; a newer Compose file doesn't change it. |
| `ALLSTARR_DATA_PATH` | `./data` | Host folder or named volume mounted at `/app/data`. |
| `PROXY_BIND_ADDRESS`, `PROXY_PORT` | `0.0.0.0`, `5274` | Host address and port for music apps. |
| `ADMIN_BIND_ADDRESS`, `ADMIN_PORT` | `127.0.0.1`, `5275` | Host address and port for the dashboard. |
| `ADMIN_BIND_ANY_IP` | `false` | Accept dashboard connections from other machines. Use it with `ADMIN_TRUSTED_SUBNETS`. |
| `ADMIN_TRUSTED_SUBNETS` | empty | Comma-separated networks allowed to open the dashboard, for example `192.168.1.0/24`. |
| `ADMIN_BASE_PATH` | empty | Path prefix when the dashboard sits behind a reverse proxy, for example `/allstarr`. |
| `BACKEND_TYPE`, `JELLYFIN_URL`, `SUBSONIC_URL` | `Jellyfin`, empty, empty | Optional start-up defaults for the media server. A connection saved in first-run setup takes precedence. |
| `SESSION_VERIFIER_URL` | `http://session-verifier:8000` | Address of the [session helper](../../sidecars/session-verifier/README.md) that signs extensions in and passes Monochrome's browser check. Empty turns its use off. |
| `SESSION_VERIFIER_INSTANCES` | `1` | `0` stops the sign-in helper's container. |
| `SESSION_VERIFIER_IMAGE` | the helper published with that release | Image of the sign-in helper, for example a copy in your own registry. |
| `ADMIN_PASSWORD_SIGN_IN` | empty | `true` turns media-server password sign-in for the dashboard back on, whatever **Settings → People and sign-in** says. It's the way back in if you allowed only single sign-on and your identity provider breaks. `false` keeps passwords off, but only while single sign-on is running. Empty leaves it to the setting. See [only allow single sign-on](webui-access.md#only-allow-single-sign-on). |

The sign-in helper runs by default. If you want it off, set both `SESSION_VERIFIER_INSTANCES=0` and an empty `SESSION_VERIFIER_URL=`; see [extension sign-in helper](deployment-profiles.md#extension-sign-in-helper). Compose hands the address to Allstarr as `Extensions__SessionVerification__BaseUrl`.

After you change a deployment value, run `docker compose up -d` to recreate the container. A few of these values also show up in the dashboard as read-only fields, so you can check what's actually in effect.

For HTTPS, a reverse-proxy path or single sign-on, see [HTTPS, private dashboard access and SSO](webui-access.md). For install, update and rollback, see [deployment](deployment-profiles.md).

## Container overrides

Besides the values above, Allstarr reads a few settings from the container environment; all other settings live in the dashboard. Add these under `environment:` in a Compose override file, then recreate the container. The Compose file also sets a few internal values, such as `Storage__DataDirectory=/app/data`; please leave those as they are.

| Variable | Default | Purpose |
| --- | --- | --- |
| `ForwardedHeaders__KnownProxies`, `ForwardedHeaders__KnownNetworks` | none | Trust forwarded client addresses and schemes from your reverse proxy. See [HTTPS and proxies](webui-access.md#keep-administration-private). |
| `Promotion__AllowedBase` | none | Optional limit on where **Add to library** may write. See [adding songs to the library](storage.md#adding-songs-to-the-media-server-library). |
| `Secrets__KeyRingPath` | `/app/data/keyring.json` | Key ring location, for an existing secret mount. It must be writable to apply a restore. |
| `Library__DownloadPath`, `Library__KeptPath` | `/app/data/downloads`, `/app/data/kept` | Put downloads and kept songs in another mounted folder. |
| `Storage__DatabaseFileName` | `allstarr.db` | Database file name inside the data folder. |
| `Setup__AutomaticLegacyImport` | on | `false` stops version 2's settings from being imported on the first start, so you can review them in the dashboard first. See [legacy import](legacy-env-import.md). |

Other product settings from a version 2 `.env` aren't read at startup. They come over once through the [legacy import](legacy-env-import.md), after which you change them in the dashboard.

## Where settings live

If you can't find something, use **Find a setting** at the top of Settings to search by name.

| Settings | Where |
| --- | --- |
| Audio quality, playback start | Settings → Sound quality |
| Source order for Search, Downloads, Streaming, Playlists and Lyrics; lyric translation; whether listeners can connect their own accounts | Settings → Music sources |
| Libraries to use, preferring your own copy, where added songs go, downloads, imported playlist matching, folders | Settings → Library |
| Apps built for Allstarr, music-client address, websites that may use the API | Settings → Apps |
| AudioMuse, mixes in apps, similar-song fallbacks | Settings → Mixes and discovery |
| Scrobbling songs from your own library, activity history retention | Settings → History and scrobbling |
| Listeners, explicit songs for everyone, media-server access, single sign-on, dashboard network | Settings → People and sign-in |
| Alert and notification channels and events ([details](notifications.md)) | Settings → Alerts |
| Song cache, streams per listener, conversions, how long searches and apps' searches wait for services | Settings → Storage and speed |
| Backups and restore | Settings → Backups |
| Health checks, check for new versions, request logging, support bundle | Settings → Health |
| Setup checklist, Allstarr 2 import | Settings → Setup guide |
| Song links, extension installs, challenge solver | Settings → Advanced |
| Each service's own settings, extensions | Sources → Services |
| Service accounts and scrobbling accounts | Sources → Accounts |
| A listener's own choices | Settings → Listening |
| Theme on this device | Settings → Appearance |
| A listener's own naming, quality and tags for library copies | Settings → Adding to the library (administrators find it in Settings → Library) |
| A listener's own alert channels | Settings → Alerts |

Most settings apply as soon as you save them. A setting marked **Restarts Allstarr** restarts it automatically after the save. The dashboard waits and reconnects when Allstarr is back; playing music pauses briefly. Fields marked as deployment values are read-only in the dashboard; you change those in `.env` or the Compose file and recreate the container.

## Music-client address

Set **Settings → Apps → Music-client address** to the address listeners enter in their music apps, for example `https://music.example.com`. Include the port and any path prefix your proxy uses. Use an absolute HTTP or HTTPS URL without credentials, a query or a fragment. Don't enter the media server's private address here.

The address shows under **Connect a music app** in each listener's settings. It only changes what people copy; it doesn't change ports, proxy routing or the media-server connection. A version 2 `PUBLIC_LISTENER_URL` comes over through the legacy import.

**Apps built for Allstarr** on the same page is off by default; the setup guide's last step has the switch too. Turn it on if you want apps such as Songbird to use Allstarr's own features (song details, synced lyrics, mixes). See the [client API](../api/README.md).

## Media server

First-run setup asks for the server type and address, then verifies a media-server administrator. The connection is saved in the database and the password is discarded; on Subsonic with **Allow Subsonic access** ticked, it is kept encrypted so Allstarr can index the library. Allstarr restarts to load it. Until then, music apps are told that Allstarr isn't set up yet. Heads up: use an address the container can reach. `localhost` inside the container is Allstarr itself, so use `http://host.docker.internal:8096` for a server on the Docker host.

Each user is created at their first verified sign-in, and their administrator role comes from the media server.

### Media-server access

For Jellyfin, playlist sync and library scans need saved access. Turn on **Allow playlist sync and library scans** in the **Media server** card in Settings → People and sign-in. It verifies a Jellyfin administrator sign-in, stores the access token encrypted for that server, and restarts Allstarr. Each listener's own library permissions still apply. Music apps keep working without it, though.

If an old `JELLYFIN_API_KEY` is still in the mounted `.env` or the container environment, the card and the setup guide offer **Verify and restore access**. With Subsonic, each listener chooses **Allow Subsonic access** themselves, at sign-in or in **Sources → My accounts**.

### Libraries to use

Allstarr indexes every music library the media server returns. If you only want some of them, choose a subset in **Settings → Library → Libraries to use**; an empty choice means all. The change applies without a restart. Every request still checks the listener's own permissions on the media server. Those checks are cached for up to 30 seconds and refreshed at sign-in.

## Provider accounts

Service credentials are saved encrypted as **Personal** or **Shared** accounts in **Sources → Accounts**. A Personal account has one owner. A Shared account has no owner, is managed by administrators, and is available to the whole household for the capabilities its service offers.

**Listeners can connect their own accounts** (Settings → Music sources) is on by default. Turning it off stops listeners adding new Personal accounts; existing accounts keep working and can still be removed. Administrators can manage every account, but playback never uses another listener's Personal account.

When a song needs a service, Allstarr uses the listener's own enabled Personal account first, then an enabled Shared account. Accounts don't grant access to media-server libraries or to another listener's playlists. Keep in mind that shared use counts against that service's limits.

Administrators can test an account: **Check again** in its menu checks each capability's connection, and **Test** on the service's page checks one. For a streaming account it then plays a short real sample (at most 64 KiB within 30 seconds, or five minutes for extensions that download before they stream) and reports whether the service supports byte ranges, its own seeking, or only sequential playback. The sample needs a known song from saved metadata; if there isn't one yet, refresh playlist metadata first.

Connection status is kept in memory per account. After a restart it starts as **Not checked yet**, and normal requests rebuild it. By default three failures start a 60-second cooldown; a rejected credential starts it at once, and a rate limit can ask for longer.

Extensions add more services. Install, update and remove them in **Sources → Services → Add extension**, or let them [update by themselves](../user-guide.md#sources). Their services and accounts then work like the built-in ones.

## Look up songs on your other services

**Look up songs on your other services** is in Settings → Advanced → Song links. It is off by default.

When it is on and your enabled services can't find a sure copy of a song by ISRC or search, Allstarr asks link services such as song.link where else the song lives. Each answer must pass the same match rules as any other match, so playback and lyrics can fall back to your other enabled services. Your existing manual matches are never changed. Turning it off keeps the links it already found.

Three optional keys sit beside it, each stored encrypted. They're asked in this order:

- **MusicLink API key**: a free key from musiclink.one. It finds songs by ISRC on Apple Music, Spotify, YouTube Music and more, and is asked first.
- **song.link API key**: with a key, the official song.link API is asked next, before song.link's public page and the other free sources.
- **SongPort API key**: a key from songport.link. Its monthly allowance is pretty small, so it's asked last, and only when nothing else found the song on another service. An answer that is only a search link is ignored.

**Wait between song.link lookups** (under the Advanced fold) defaults to 6000 ms and accepts 1000 to 60000 ms. Link services' rate limits and `Retry-After` replies are honoured. These settings restart Allstarr when saved.

## Metadata service

MusicBrainz settings are in **Sources → Services → MusicBrainz enrichment**: the metadata source identifier, service URL, request interval (default 1000 ms, 100 to 60000; requests to musicbrainz.org itself are never closer than 1000 ms, its published limit, so a shorter interval only applies to a mirror such as your own MusicBrainz server) and an optional authorized user-agent override. The public MusicBrainz service needs no account. Saving restarts Allstarr. Recording lookups run as low-priority background jobs.

You can point Allstarr at another service that speaks the read-only MusicBrainz `/ws/2` API. Give it its own source identifier so cached answers are kept apart, and please ask that service's operator before you use it. For example, BrainzMash uses `brainzmash` and `https://api.brainzmash.cc/ws/2` once it has approved Allstarr's user agent. Don't use `https://lidarrapi.brainzmash.cc`; that's a different API. A 401 or 403 means access isn't set up, not that a recording is missing.

MusicBrainz is busy a lot, so Allstarr also asks VideoLAN's copy of it at `https://mb.videolan.org/ws/2`, which is brought up to date once a day. Each lookup goes to whichever of the two is free sooner, each at most once a second, and if one doesn't answer, the other one does. **Second metadata service URL** takes another mirror instead, or leave it blank to ask only musicbrainz.org. If you point the first URL at your own server, VideoLAN's isn't asked.

Leave the user-agent override blank: Allstarr identifies itself with its own version. Only use an override with the metadata service operator's permission, and please never copy another application's identity.

## Spotify compatibility

Public Spotify playlists are read with an anonymous web session. Private playlists and Liked Songs need a connected Spotify account. Playlist imports accept a playlist ID, a `spotify:playlist:` URI or an `https://open.spotify.com/playlist/…` link.

Spotify's private web API changes from time to time (it's private, after all). **Sources → Services → Spotify** has advanced fields for the Pathfinder endpoint, the library, playlist and Liked Songs query hashes, the token endpoint and the public TOTP secrets URL. The shipped values are the defaults. A persisted-query failure points to a change on Spotify's side; please check new values against a trusted, current source before you change them. A failed response never publishes a partial playlist.

## Explicit songs

**Explicit songs for everyone** is in Settings → People and sign-in.

- **Show everything** (default).
- **Hide clean/edited versions** hides only clean or edited versions. Naturally clean, explicit and unrated songs stay.
- **Clean only** needs proof that a song is clean, including songs from your own library. Missing or unknown ratings are hidden. In playlists, a verified clean version replaces an explicit entry when title, artist, album, version and duration agree; otherwise the entry is skipped. Lyrics come only from your media server or kept copies.

Listeners can pick **Clean only** for themselves in Settings → Listening when the household shows everything, but they can't loosen a household **Clean only**. The same page has **Mark external songs** ([A]) and **Mark explicit songs** ([E]), both on by default.

## New version check

Once a day, at 05:20 UTC and once on the very first start, Allstarr asks GitHub which versions are out:

| | |
| --- | --- |
| Address | `https://api.github.com/repos/SoPat712/allstarr/releases?per_page=50` |
| Sent | `User-Agent: Allstarr` and `Accept: application/vnd.github+json`, the same for every installation: no id, no version, no cookies |
| Kept | the release tags and whether each is a pre-release |
| Turn it off | **Settings → Health → Check for new versions**. Nothing is asked while it's off. |

When a newer version is out, administrators see it on Home and in **Settings → Health**. A finished version such as `3.0.0` only hears about finished versions; a beta or a release candidate also hears about newer betas and candidates. Allstarr never updates itself: you do that, as [deployment](deployment-profiles.md) describes.

If your server can't reach GitHub, or GitHub is busy, nothing happens and it asks again the next day. The run shows in **Activity → Everyone → Tasks** as **Check for a new version**, and the reason is in the container's log at debug level.

## Optional services

You don't need to edit the Compose file to turn optional containers on and off:

- The extension sign-in helper is on by default, and [two lines in `.env`](deployment-profiles.md#extension-sign-in-helper) turn it off. The [session verifier](../../sidecars/session-verifier/README.md) page says what it does.
- The Apple gateway is off by default. It's built on your machine from a clone of the repository, with `./allstarr.sh enable apple`. See [Apple downloads](apple-download-provider.md) and [deployment](deployment-profiles.md#optional-apple-downloads).
