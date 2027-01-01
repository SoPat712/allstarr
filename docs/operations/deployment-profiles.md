# Deployment profiles

Allstarr runs as one core container, plus a small sign-in helper for extensions that runs by default (you can turn it off). The optional `apple` profile adds containers for Apple Music playback and downloads; `./allstarr.sh` saves it in `.allstarr-profiles` and starts it with the core.

## Install

You need Docker with the Compose plugin. Make a folder on a local disk, download the Compose file into it and start it:

```bash
mkdir allstarr
cd allstarr
curl -fLO https://raw.githubusercontent.com/SoPat712/allstarr/beta/docker-compose.yml
docker compose up -d
```

The Compose file is all you need. Which link to use depends on the version you want:

| Version | Link to `docker-compose.yml` |
| --- | --- |
| Newest version 3 beta | `https://raw.githubusercontent.com/SoPat712/allstarr/beta/docker-compose.yml` |
| One exact version, from `3.0.0-beta.16` on | `https://github.com/SoPat712/allstarr/releases/download/v<version>/docker-compose.yml` |
| Newest stable version, once 3.0.0 is out | `https://github.com/SoPat712/allstarr/releases/latest/download/docker-compose.yml` |

The last one doesn't work yet: GitHub's latest release and the default branch, `main`, are still version 2. Each release also has the example settings attached, as `example.env`.

This downloads and starts two images: Allstarr, and the extension sign-in helper. The Compose file of a release always names the pair that release published. If the helper's image can't be downloaded, Compose builds it from this repository instead, which takes a minute or a few. Allstarr's only persistent mount is `./data:/app/data`; the helper keeps nothing. You don't need a `.env` file. Music apps use port 5274. The dashboard is at `http://localhost:5275`, bound to the host's loopback address.

On a server without a desktop, reach the dashboard through an SSH tunnel, for example `ssh -L 5275:127.0.0.1:5275 you@server`, then open `http://localhost:5275` on your own computer. To open it from your network instead, see [keep administration private](webui-access.md#keep-administration-private).

Open the dashboard, choose Jellyfin or Subsonic / OpenSubsonic, and verify a media-server administrator. Use an address the container can reach; `localhost` inside the container is Allstarr itself. The connection is saved in the database and the password is discarded, except on Subsonic with **Allow Subsonic access** ticked, where it is kept encrypted so Allstarr can index the library. Until then, music apps on port 5274 are told that Allstarr isn't set up yet. Allstarr restarts and opens the setup guide, keeping the administrator who just connected signed in; if that sign-in couldn't be kept (the media server didn't answer, say), it asks for the same account once more. The guide remembers reviewed and skipped steps across browsers; reopen it from **Settings → Setup guide** without resetting anything. Settings and accounts live in the dashboard; see [configuration](configuration.md). If the media server can't be reached, the dashboard doesn't open or apps can't sign in, [troubleshooting](troubleshooting.md) should help.

## Start from nothing

This is for you if you don't have a media server at all yet. **If you already run Jellyfin, Navidrome or another Subsonic server, on this machine or any other, don't use this part:** the [normal install](#install) connects to the one you have, and this would give you a second, empty one.

It's the normal install plus one more file, which adds a new media server next to Allstarr. Pick Jellyfin or Navidrome. If you can't decide, I'd take Jellyfin: it's what Allstarr is tested with the most, and Allstarr can only [add songs to your library](../user-guide.md#adding-to-your-library) there.

With Jellyfin:

```bash
mkdir -p allstarr/music
cd allstarr
curl -fLO https://raw.githubusercontent.com/SoPat712/allstarr/beta/docker-compose.yml \
  -o docker-compose.override.yml https://raw.githubusercontent.com/SoPat712/allstarr/beta/docker-compose.new-jellyfin.yml
docker compose up -d
```

With Navidrome:

```bash
mkdir -p allstarr/music
cd allstarr
curl -fLO https://raw.githubusercontent.com/SoPat712/allstarr/beta/docker-compose.yml \
  -o docker-compose.override.yml https://raw.githubusercontent.com/SoPat712/allstarr/beta/docker-compose.new-navidrome.yml
docker compose up -d
```

The second file is saved as `docker-compose.override.yml`, the name Compose reads by itself. Releases from `3.0.0-beta.16` on have both files attached too, so if you want one exact version, take everything from the same release.

Put your music in the `music` folder. If it's already somewhere else, make a file called `.env` in the `allstarr` folder before you start, with one line in it:

```dotenv
MUSIC_PATH=/path/to/your/music
```

Then set the two up, the media server first:

1. Open the media server and create your account there. It becomes the administrator. Please do this right after starting, since until then anybody on your network could create it.
   - Jellyfin is at `http://<your server>:8096`. Its setup asks for a library too, so add one of the type **Music** with the folder `/music`. If your songs aren't there after a few minutes, start another library scan from Jellyfin's dashboard: its very first one can miss a library you add right after starting.
   - Navidrome is at `http://<your server>:4533` and finds `/music` on its own.
2. Open the dashboard at `http://localhost:5275` ([through a tunnel](#install) on a server without a desktop). **Connect your media server** already lists the new one, as `http://jellyfin:8096` or `http://navidrome:4533`. Choose it and sign in with the account you just made. The setup guide takes it from there.
3. Connect your music apps to Allstarr, on port 5274, and not to the media server's own port.

You're running two projects now, and it helps to know which is which:

| | Media server | Allstarr |
| --- | --- | --- |
| Made by | [Jellyfin](https://jellyfin.org) or [Navidrome](https://www.navidrome.org). I have nothing to do with either; the file uses the image they publish | Me |
| Comes from | `docker-compose.override.yml` | `docker-compose.yml` |
| Keeps its data in | `./jellyfin` or `./navidrome` | `./data` |
| Your music folder | Reads it, can't write to it | With Jellyfin, can write to it, but only does when somebody asks for that, such as adding a song to the library or saving lyrics to its file. With Navidrome, never sees it |
| Help | Their documentation and forums | [Troubleshooting](troubleshooting.md) |

[Updating Allstarr](#update) replaces `docker-compose.yml` only, so your media server stays on the version it has. To move it to a newer one, set `MEDIA_SERVER_IMAGE` and run `docker compose up -d`, after reading that project's release notes. Allstarr's backups don't include the media server or your music, so please back up `./jellyfin` or `./navidrome` and your music folder yourself.

These settings go in `.env`, and all of them are optional:

| Setting | Default | What it does |
| --- | --- | --- |
| `MUSIC_PATH` | `./music` | The one folder with your music |
| `MEDIA_SERVER_PORT` | `8096` for Jellyfin, `4533` for Navidrome | The port you open the media server on. Allstarr's address for it stays the same |
| `MEDIA_SERVER_BIND_ADDRESS` | `0.0.0.0` | `127.0.0.1` keeps the media server off your network. Your apps don't need it, since they go through Allstarr |
| `MEDIA_SERVER_IMAGE` | A fixed version | Another version of the same media server |

## Update

Before you update, create and download a backup in **Settings → Backups**, and keep the previous image and a stopped copy of the data folder. If you forget, Allstarr saves a backup by itself before an update changes its database. With a database of a few gigabytes that first start takes half a minute longer.

If your installation was upgraded from version 2, keep its own Compose file: change the image in `docker-compose.override.yml`, as in [step 4 of the upgrade](#step-by-step), then run `docker compose up -d --no-deps allstarr`. The rest of this section isn't for you.

Everyone else runs this in the folder with the Compose file, using the link you [installed from](#install):

```bash
curl -fLO https://raw.githubusercontent.com/SoPat712/allstarr/beta/docker-compose.yml
docker compose up -d
```

The new file names the new images. Compose downloads them first and only then recreates the containers, so if a download fails, the old version keeps running. The new file replaces the old one: keep your own changes in `.env` or `docker-compose.override.yml`, which plain `docker compose` reads by itself.

To stay on one version, keep its Compose file. `ALLSTARR_IMAGE` in `.env` wins over the Compose file, so a newer file changes nothing about Allstarr while that line is there. `.env.example` used to come with one; if you copied it, delete the line to get updates again.

Old images stay on disk until you delete them. Once you're happy with the new version, `docker image ls` shows them and `docker image rm ghcr.io/sopat712/allstarr:<old version>` removes one. Hang on to the last one until then, since that's your way back.

### With a clone of the repository

If you cloned the repository, which used to be the way to install, your folder keeps working and you don't have to move anything. Update with:

```bash
git pull
docker compose up -d
```

`git pull` brings the Compose file of the newest beta. `./allstarr.sh` is a helper script for a clone. You need it for the [Apple extra](#optional-apple-downloads), so with that one, run `./allstarr.sh update` after the pull instead. For everything else, plain `docker compose` does the same job. It reads your `docker-compose.override.yml` too.

- `./allstarr.sh update` checks the deployment files, pulls the configured images and recreates the saved profiles. A failed pull or Apple build stops startup. It doesn't change Git files or delete volumes.
- `./allstarr.sh up` starts the saved profiles without pulling newer images.
- `./allstarr.sh status` lists their containers.
- `./allstarr.sh logs [service]` follows their logs.
- `./allstarr.sh down` stops the saved deployment without deleting its volumes.

An earlier installation may keep its data in the project's `allstarr-data` volume. When `ALLSTARR_DATA_PATH` is unset and `./data` is missing or empty, `up` and `update` keep using that volume: the script adds `ALLSTARR_DATA_PATH=allstarr-data` to `.env` and reports it. Keep the same Compose project name, including any `COMPOSE_PROJECT_NAME`. Nothing gets copied or moved. If both the volume and `./data` hold data, startup stops until you choose `ALLSTARR_DATA_PATH=./data` or `ALLSTARR_DATA_PATH=allstarr-data`. That check needs the configured Allstarr image to be available locally. Plain `docker compose up` doesn't run this check.

## Optional Apple downloads

The `apple` profile adds Allstarr's Apple gateway and the wrapper it uses. Neither publishes a host port.

Both are built on your machine, so this extra needs a clone of the repository. If you installed with just the Compose file, move your installation into a clone once, and update it [as a clone](#with-a-clone-of-the-repository) from then on. In your current folder:

```bash
docker compose down
git clone --branch beta https://github.com/SoPat712/allstarr.git ../allstarr-clone
sudo mv ./data ../allstarr-clone/
cd ../allstarr-clone
docker compose up -d
```

If you have a `.env` or a `docker-compose.override.yml`, move them along before you start it. If you [started from nothing](#start-from-nothing), `music` and the `jellyfin` or `navidrome` folder have to come along too.

First, get a supported Apple Music for Android APK or APKM legally. In **Sources → Services → All → Apple Music**, choose **Sign in to Apple Music**, open **Advanced setup** and upload the package. Then run:

```bash
./allstarr.sh enable apple
```

The architecture is detected automatically; pass `x86_64` or `arm64-v8a` when needed. Uploads are stored in `data/apple-upload` with the default layout. The script finds a custom bind-mounted data path from Compose, and also accepts the older `.apple-provider/incoming` staging folder. With a named volume or another layout, pass the package path yourself: `./allstarr.sh enable apple /path/to/package.apkm x86_64`.

The command verifies the package and the locked wrapper inputs, builds the local Apple images, saves the profile and starts it. It needs Git, jq and unzip. `./allstarr.sh prepare-apple` verifies and builds without starting. `install-apple` is an older name for `enable apple`.

Then set **Optional download gateway URL** to `http://apple-gateway:8000` on the Apple Music service, sign in and test. See [Apple downloads](apple-download-provider.md).

```bash
./allstarr.sh disable apple
```

This stops and removes the two Apple containers and forgets the saved profile. It keeps gateway data, wrapper sessions, Allstarr's records and media. Plain Compose doesn't read `.allstarr-profiles`; pass `--profile apple` yourself when you run Compose by hand. Neither way needs the Docker socket mounted in Allstarr.

Spotify lyrics run inside Allstarr with a connected Spotify account and need no profile.

## Extension sign-in helper

Some extensions, such as Deezer and Tidal from the SpotiFLAC catalog, sign in through `api.zarz.moe`, which asks for a check page when they first sign in and now and then after. A small Chromium service, the session verifier, completes that check for Allstarr: when an extension is turned on, when its sign-in runs out, and when you choose **Sign in**. One check covers all extensions of that service. You only see the page to do it by hand if the helper couldn't. It also passes Monochrome's browser check, so the built-in Monochrome source can play. It runs by default, publishes no host port and stores no provider sessions.

To turn it off, put these two lines in `.env` and run `docker compose up -d`:

```bash
SESSION_VERIFIER_INSTANCES=0
SESSION_VERIFIER_URL=
```

That removes its container, but Compose would still download the helper's image with every update. To skip that too, name Allstarr when you start or update it: `docker compose up -d allstarr`. In a clone, `./allstarr.sh disable sessions` does all of this for you.

With it off, an extension that needs the check shows it on its page under **Sources**, and you complete it in your browser. Monochrome's page says **Needs a browser check**, and your other sources play its songs. Saved connections are kept. To turn it back on, delete the two lines and run `docker compose up -d`. See the [session verifier](../../sidecars/session-verifier/README.md) for its limits and retries.

## Upgrade from version 2

This section is for you if you run version 2 with its own Compose file and `.env`. Version 3 starts with both as they are and brings the old settings over by itself on its first start (on a Subsonic server, what belongs to the whole household; one listener's accounts, playlists and kept songs wait for an administrator). Nothing in the version 2 files and folders is changed, so you can always go back.

### Your Compose file

You don't have to change it at all. Keep the Compose file, `.env`, folders and Compose project name as they are, and don't switch to the new default layout during the upgrade. Only the image changes, and step 4 below does that in a separate override file.

Version 3 reads what it needs from the old setup:

- The media-server type and address (`BACKEND_TYPE`, `JELLYFIN_URL` or `SUBSONIC_URL`), so music apps keep working before you import anything.
- The dashboard network settings `ADMIN_BIND_ANY_IP` and `ADMIN_TRUSTED_SUBNETS`, with the same effect as in version 2.
- The cache, download and kept folders. Version 3 keeps its database and key ring in an `allstarr-v3` folder inside the cache folder (`/app/cache/allstarr-v3` in the container). The first version 2 Compose files had no cache folder; there it uses a hidden `.allstarr-v3` folder inside the download folder. Songs it saves go into an `Allstarr` subfolder of the kept and download folders. See [imported version 2 media](storage.md#imported-version-2-media).

The old Valkey and Spotify-lyrics containers keep running beside it. Version 3 doesn't use them; see [tidy up afterwards](#tidy-up-afterwards).

### Step by step

Run the commands in the folder that holds the version 2 `docker-compose.yml`.

1. Note the image version 2 runs, and give it a second name so a later pull can't replace it:

   ```bash
   docker compose images allstarr
   docker tag ghcr.io/sopat712/allstarr:latest allstarr:v2-rollback
   ```

   If the first command shows a different repository or tag than the example, use those.
2. Stop version 2:

   ```bash
   docker compose stop allstarr
   ```

3. Back up the stopped installation. With the default folders, all of them sit next to the Compose file:

   ```bash
   sudo cp -a . ../allstarr-v2-backup
   ```

   If `.env` sets `DOWNLOAD_PATH`, `KEPT_PATH`, `CACHE_PATH` or `REDIS_DATA_PATH` to folders elsewhere, copy those too. Then check that the copy holds `.env`, `docker-compose.yml` and every folder.
4. Point Allstarr at version 3. Create `docker-compose.override.yml` next to `docker-compose.yml`:

   ```yaml
   services:
     allstarr:
       image: ghcr.io/sopat712/allstarr:3.0.0-beta.21
   ```

   Compose reads this file on its own when you run it without `-f`. If you start Allstarr with `-f`, add `-f docker-compose.override.yml` after your own files.
5. Start version 3:

   ```bash
   docker compose pull allstarr
   docker compose up -d --no-deps allstarr
   ```

   Version 3 imports your old settings by itself on this first start, before it opens its ports, then restarts once to load the saved media-server connection. On a Subsonic server it imports what belongs to the whole household; personal Last.fm and ListenBrainz accounts, playlists and kept songs wait for step 7. The container log (`docker compose logs allstarr`) says what was imported, or why the import was left for you; see [automatic import on the first start](legacy-env-import.md#automatic-import-on-the-first-start). Music apps keep working against your library once the ports are open, and `/health` on the music port answers.
6. Open the dashboard at the same address as before and sign in with a media-server administrator account. If the page says the dashboard is not open to this computer, let your browser in with an access code as described under [the dashboard doesn't open](#if-something-goes-wrong). When the import already ran by itself, Home says **Your Allstarr 2 settings were brought over**; **See what was imported** opens the setup guide's **Review previous settings** step with **What was imported**. On Subsonic your first sign-in opens the setup guide itself, and the same list is in that step. On Jellyfin you can then go on to step 11; on Subsonic, go on with step 7 to bring over what waited for you. Otherwise **Continue setup** opens the guide at that step. You can always reach the guide from **Settings → Setup guide**.
7. Otherwise, in the **Bring your Allstarr 2 setup over** card, choose **Show what will be imported**. This reads the `.env` that the version 2 Compose file mounts into the container. You can instead choose a saved copy under **Or use another file** and then **Show what will be imported**. If no `.env` is mounted, see [no `.env` file mounted](legacy-env-import.md#no-env-file-mounted).
8. Read the preview. **Will be imported** lists your media-server connection, accounts, playlists, settings and kept songs. **Needs you after the import** lists what you have to choose or set up yourself. **Not imported** counts the settings that stay in your Compose file, the ones version 3 no longer uses and the empty ones. Don't worry about notes in red that only say a value you already saved wins. An invalid value, an incomplete service sign-in, or a media-server type or address that doesn't match the running one keeps **Import** unavailable until you fix the file.
9. Choose **Import**. Do this within 15 minutes of the preview, in the same browser session; after that, show the preview again. **Cancel** closes the preview without importing anything.
10. When the import saved the media-server connection or a setting that needs a restart, Allstarr restarts itself inside the same container. The page reloads when Allstarr is back.
11. Read **What was imported** in the card. Each imported account shows **switched on** or **left off** with the reason. The list stays in this step, so you can come back to it after the restart. Then choose **Continue** and work through the rest of the guide. **Keep your existing songs** follows the check of your old kept and downloaded files, and **Finish the upgrade** asks for a backup.
12. Check the upgrade: play a song from your library and a streamed song in a music app, and look in **Activity → Jobs** for **Import existing media** and, from about 15 minutes after the import, **Update playlist**.
13. In **Settings → Backups**, choose **Back up now**, wait until the status shows the new backup, then **Download** it.

**Finish setup** at the bottom of the guide marks the remaining optional steps as skipped. You can reopen the guide later; nothing is reset.

### What comes across

The import brings over:

- The media-server connection, when none is saved yet, and an old Jellyfin API key once it passes an administrator check.
- Settings that still exist in version 3, such as the explicit filter, download and storage mode, quality, source order, cache times, scrobbling switches, the music-client address and the library named by `JELLYFIN_LIBRARY_ID`. A setting that already has a saved value keeps it.
- Shared Deezer, Qobuz and Spotify accounts, and your own Last.fm and ListenBrainz accounts. The personal ones belong to the administrator who runs the import; an import that runs by itself on Jellyfin gives them to the administrator version 2 named in `JELLYFIN_USER_ID`, or to the server's only administrator. On Subsonic they, the playlists and the kept songs wait until an administrator runs the import in the dashboard.
- Spotify playlists from `SPOTIFY_IMPORT_PLAYLISTS`, with their schedules.
- Extension registries, switched off.
- A record of the kept and downloaded files, which stay where they are.

It leaves behind:

- Hearts and manual match fixes that version 2 kept only in Valkey, the Valkey cache, and old mapping files.
- SquidWTF and its settings. The service is retired, and no replacement is chosen for you; pick your services in **Sources → Services**. Without a streaming account, add the SpotiFLAC extension catalog from the setup guide's **Choose your sources** step and install a service from it; see [what import does not do](legacy-env-import.md#what-import-does-not-do).
- The old Apple all-in-one address; see [Apple downloads](apple-download-provider.md).
- Single sign-on values, which the preview shows for you to set up again in **Settings → People and sign-in**.
- Deployment values such as ports, image and folders. They stay in the Compose file and `.env`.
- Other listeners' accounts. Each listener connects their own in **Sources**.

The full rules are in [legacy `.env` import](legacy-env-import.md#what-is-imported).

### Your playlists

Each Spotify playlist becomes a playlist link owned by the administrator who ran the import. It is linked to the media-server playlist named in the old setting and keeps its old schedule. Times in the schedule are UTC.

- The first sync of each playlist starts about 15 minutes after the import, one playlist every two minutes. After that, each follows its schedule.
- Until its first sync, a playlist shows only the songs already in the media-server playlist.
- A sync writes the songs you own into the media-server playlist. Streamed songs appear in the playlist when apps open it through Allstarr. The playlist's name, description and cover stay as they are.
- Songs follow the source order, including songs that were already in the media-server playlist. When the source drops a song, the next sync takes it out again. Songs that are in the playlist but not in the source at the first sync stay, after the source's songs. The old "local tracks first or last" rule is gone.
- If Jellyfin's Spotify Import plugin put your songs into the playlist, switch its schedule off after the upgrade. Allstarr does that itself now, and with two tools writing the same playlist, old songs can stay behind.
- An old entry without a media-server playlist id is linked to the playlist with exactly that name, when there is exactly one. With none or several, it is listed under **Needs you after the import** and is not imported.
- A playlist whose Spotify account did not pass its check is imported paused, with the reason. If Spotify just couldn't be reached during the upgrade, Allstarr keeps checking for about a day and starts the playlist by itself. Otherwise, sign in to Spotify again in **Sources → Accounts**, then resume the playlist in **Library → Playlists**; it syncs right away.
- A playlist that needed something the import couldn't find, such as a Spotify account, is listed under **Needs you after the import** and is not imported. Connect the account and run the import again, or add the playlist with **Import playlist** in **Library → Playlists**.

Imported playlists show in **Library → Playlists**, and their schedules in **Activity → Tasks**.

### Accounts that stayed off

An imported account is turned on only when its saved sign-in works. One whose sign-in has expired stays off, with the reason in the import result. To fix it:

1. Open **Sources → Accounts** and find the account.
2. In its menu, choose **Sign in again** and enter a current sign-in for that service.
3. Choose **Check again**, then **Turn on**. In the account's own panel the same switch is **Use this account**.

Keep the imported account rather than removing it: imported playlists are linked to it. Once a Spotify account is on, open each affected playlist in **Library → Playlists** and choose **Actions → Update now** to sync it at once.

### If something goes wrong

- **The container stays stopped after the import.** The import is saved before Allstarr restarts, and Allstarr normally starts again inside the same container. If it couldn't and your container has no restart policy, run `docker compose up -d --no-deps allstarr`.
- **The dashboard doesn't open.** Version 3 uses the same `ADMIN_BIND_ANY_IP` and `ADMIN_TRUSTED_SUBNETS` values as version 2, so use the address and computer that worked before. With `ADMIN_BIND_ANY_IP=false`, the version 2 default, an unchanged version 2 Compose file lets no other computer into the dashboard. Open `http://your-server:5275` anyway: a browser gets a page that names the address it came from and offers two ways in.
  - **An access code, for that browser alone.** Choose **Write an access code to the log**, read the code with the command the page shows (`docker compose logs --since 20m allstarr | grep -o '"AccessCode":"[^"]*"' | tail -n 1`), and enter it. The code works once, for 15 minutes. That browser then reaches the dashboard for 30 days and you sign in as usual; nothing in `.env` changes. After 30 days, or in another browser, use a new code.
  - **The two lines, for a whole network.** Set `ADMIN_BIND_ANY_IP=true` and `ADMIN_TRUSTED_SUBNETS` to the network the page shows, for example `192.168.1.0/24`, in `.env`, then run `docker compose up -d --no-deps allstarr`. On Synology, Docker Desktop and rootless Docker, every computer reaches Allstarr from Docker's own network, so the page shows that network and allowing it allows everyone who can reach port 5275. Once `ADMIN_BIND_ANY_IP` is on, access codes are no longer offered or accepted.

  The page offers neither to an address on the public internet. See [keep administration private](webui-access.md#keep-administration-private).
- **An account stayed off.** See [accounts that stayed off](#accounts-that-stayed-off).
- **A playlist didn't sync.** Wait 15 minutes after the import plus two minutes for each playlist before it. Then look in **Activity → Jobs** for a failed **Update playlist** job and its next step. The usual cause is a Spotify account that stayed off. Once fixed, open the playlist in **Library → Playlists** and choose **Actions → Update now**, or **Run now** on its schedule in **Activity → Tasks**.
- **You want to run the import again.** Before you import, **Cancel** drops a preview. After an import, importing the same file again changes nothing when nothing is missing; the card says so. Importing again, with the same or a changed file, adds only what is still missing: settings that have no saved value, accounts for services that have none, and playlists that aren't linked yet. To change something already imported, change it in the dashboard.
- **You want version 2 back.** See [go back to version 2](#go-back-to-version-2).

### Go back to version 2

Version 3 doesn't change the version 2 `.env`, Compose file or folders, so going back needs no restore:

1. Stop version 3:

   ```bash
   docker compose stop allstarr
   ```

2. Put the old image back. Change the image in `docker-compose.override.yml` to `allstarr:v2-rollback` (the name from step 1), or delete the override file if the old tag in `docker-compose.yml` still points to version 2.
3. Start version 2 without pulling:

   ```bash
   docker compose up -d --no-deps --pull never allstarr
   ```

Settings, accounts and playlist links made in version 3 live in its own database, which version 2 doesn't read. Songs that version 3 saved stay in the `Allstarr` subfolders. If you tidied up first, restore the backup from step 3 instead. Never run both versions at the same time.

### Tidy up afterwards

Nothing has to be removed for version 3 to work. I'd only tidy up once playback, accounts and the first playlist syncs have worked for a while, you have downloaded a verified backup, and you are sure you won't go back: version 2 needs everything below.

- Remove the `valkey` and `spotify-lyrics` services, and the `depends_on` entries for them under `allstarr`, from the Compose file. Then delete the Valkey data folder (`redis-data` by default).
- Remove the `/var/run/docker.sock` mount. Version 3 restarts itself without it.
- Remove `.env` lines that the import brought over or left behind. Keep `BACKEND_TYPE`, `JELLYFIN_URL` or `SUBSONIC_URL`, the `ADMIN_` network values and the folder paths; the version 2 Compose file falls back to other defaults without them. If you're unsure about a line, just leave it.
- Keep the cache folder: it now holds the database and key ring.

An unchanged version 2 Compose file has no Apple services. Adding Apple is a separate change with the current helper and profiles; see [optional Apple downloads](#optional-apple-downloads). Keep the cache, kept and download container paths when you do.

## Backup, restore and rollback

Use **Settings → Backups** for verified archives of the database, key ring and installed extensions. The archive excludes media, cache, deployment configuration, and optional provider sessions. Stop Allstarr before you copy the complete data folder, and include external mounts and optional provider volumes separately. [Storage operations](storage.md) has the restore steps and how copied folders are checked.

To roll back, stop the new container, restore the complete pre-upgrade folders to their original mounts, and select the previous image. For a new-layout installation, set `ALLSTARR_IMAGE` to its saved tag or digest in `.env`, then run `docker compose up -d --no-deps --pull never allstarr`. Keep the failed upgrade's folders separately for inspection. Never run an older image against a database a newer version has migrated. To go back from version 3 to version 2, see [go back to version 2](#go-back-to-version-2).

Use the same Compose project name and all original mounts. Check music-app playback, dashboard access and accounts before you let listeners back in. And please never use `down -v` during recovery.

## Source development

Source builds use the developer script under `tools/`:

```bash
./tools/develop.sh mode source
./tools/develop.sh up
./tools/develop.sh update
```

The script adds `tools/docker-compose.source.yml` to the base file. `up` builds Allstarr and the sign-in helper from the current checkout. `update` needs a clean tracked tree on a tracked branch; it fast-forwards and builds before recreating. It supports Git worktrees and does not prune shared images or build caches. `./tools/develop.sh mode release` returns to published images. If an older installation saved source mode, `./allstarr.sh` stops and points you to the developer script.
