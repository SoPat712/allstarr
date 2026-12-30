# Legacy `.env` import

Version 3 brings the safe settings from a version 2 `.env` over through an import. It runs by itself on the first start, and an administrator can also preview and confirm it in the dashboard. Before the import, version 3 reads only a few deployment values from the old file, such as the media-server address and the dashboard network settings. This page explains the import itself; for the whole upgrade, from backup to tidy-up, follow [upgrade from version 2](deployment-profiles.md#upgrade-from-version-2).

## Automatic import on the first start

When version 3 starts with version 2's settings (the mounted `.env`, or the old Compose file's environment), nothing has been imported yet and nobody has gone through setup, it imports them by itself. This is there for installations that an automatic image update moves to version 3, so music apps, service accounts, playlists and scrobbling keep working even if nobody opens the dashboard.

- On Jellyfin, it acts as the media server's administrator: the account version 2 named in `JELLYFIN_USER_ID` when that account is an administrator, otherwise the server's only administrator.
- It is the same import as the one below. Accounts that still sign in are switched on; the others stay off with their reason. Playlists are linked with their schedules, and your personal Last.fm and ListenBrainz accounts go to that administrator.
- Allstarr then restarts once, inside the same container, to load the saved media-server connection, so it also comes back when your container has no restart policy. The import runs before the music and dashboard ports open and the restart follows at once, so no music app is cut off; the first start takes a few seconds longer, and at most a minute longer when a service is slow to answer. If the media server answers only later, the import and its restart happen then, and `/health/ready` answers 503 from the import until the restart.
- An account whose service couldn't be reached, for example because the internet wasn't up yet, is checked again for about a day. Once its sign-in is confirmed, Allstarr switches it on and starts the playlists that waited for it. An account whose sign-in was rejected stays off until you sign in again, and anything you changed yourself is left alone.
- A value that can't be read, such as an empty address for the server you don't use or a Qobuz user ID without its token, is passed over, and the rest is still imported. The container log names each one by its setting and line, never by its value.
- The container log says what was imported. The setup guide's **Review previous settings** step shows **What was imported**, with each account's state, until an administrator marks it as read. The import's entry in **Activity** opens the same report.

Unfortunately a Subsonic server can't tell Allstarr who its administrator is, so there the first start imports only what belongs to the whole household: the media-server connection, the settings, the shared service accounts (Deezer, Qobuz, Spotify) and extension catalogs. Your personal Last.fm and ListenBrainz accounts, playlists and kept files belong to one listener; they wait, and the log and the setup guide say so. They are brought over when an administrator signs in and runs the import from **Review previous settings**; everything already imported is kept as it is.

The same happens on Jellyfin when Allstarr can't tell who should take the personal part: version 2's settings hold no `JELLYFIN_API_KEY`, the media server refuses it, or the server has several administrators and version 2 named none of them. The old key isn't saved then; the import you run as an administrator checks it and saves it.

It is left for you, with a line in the container log saying why, when the media-server address is missing or the settings file can't be read at all. When the media server doesn't answer yet, Allstarr tries again for about a day.

If you'd rather review the import before anything is saved, add `Setup__AutomaticLegacyImport=false` to the container's environment and import from the dashboard as described below.

## Using the import

1. Sign in to the dashboard as a media-server administrator.
2. Open the setup guide's **Review previous settings** step. After an automatic import, Home's **See what was imported** opens it; before one, **Continue setup** does. Later, you'll find it in **Settings → Setup guide**. An installation that started fresh, without version 2's settings, has no such step; that page has a **Bring settings over from Allstarr 2** section instead, where you can upload an old `.env`.
3. In the **Bring your Allstarr 2 setup over** card, choose **Show what will be imported** to read the `.env` mounted in the container, or choose a file under **Or use another file** and then **Show what will be imported**. An uploaded file's name must end in `.env`, and it can be up to 1 MiB.
4. Review the preview. **Will be imported** lists your media-server connection, accounts, playlists, settings and kept songs; **Needs you after the import** lists what you have to choose or set up yourself; **Not imported** counts the settings that stay in your Compose file, the ones version 3 no longer uses and the empty ones. Each count opens to show the setting names. Notes in red include values you already saved, which win and don't block anything. An invalid value, an incomplete service sign-in (such as a Qobuz token without `QOBUZ_USER_ID`), or a media-server type or address that doesn't match the running one blocks the import until you fix the file.
5. Choose **Import**. A preview lasts 15 minutes and works only in the administrator session that made it. **Cancel** drops it.
6. When the import saved the media-server connection or a setting that needs a restart, Allstarr restarts itself and the page reloads.
7. Review **What was imported**. Each imported account shows **switched on** or **left off** with the reason. The same list stays in this step, so you can read it again after the restart. Fix accounts that stayed off in **Sources → Accounts**; see [accounts that stayed off](deployment-profiles.md#accounts-that-stayed-off).
8. Check the imported playlists in **Library → Playlists**, and the file check in **Activity → Jobs** (**Import existing media**).
9. Create and download a verified backup in **Settings → Backups**.

Importing from this step marks **Review previous settings** as reviewed, but it doesn't finish the whole guide. After an import that ran by itself, the step stays open until an administrator reviews it, which also marks **What was imported** as read.

One hard rule: version 2 and version 3 must never run against the same cache, download, kept or library folder at the same time.

## No `.env` file mounted

The version 2 Compose file mounts `.env` into the container, and **Show what will be imported** reads that copy. If no `.env` is mounted, the import reads the old settings from the container's environment instead. It can then only see what the old Compose file passed into the container, so settings that were only in `.env` and never passed in come over only when you upload the `.env` file.

When both are there, a container made from a version 2 Compose file takes the media-server type and address from `.env`, as version 2 did. An image updater copies the old container's environment, so that can still name a server you changed in version 2's dashboard later. For who may open the dashboard, the container's own values win, so an old line in `.env` never opens a dashboard you closed.

## What is imported

The import only recognises known settings; it never copies unknown keys.

| Kind of value | Result |
| --- | --- |
| Deployment values | Ports, image, storage, key ring and mount settings are shown for review and stay in the Compose file and `.env`. The active media-server connection, already verified, is saved once. Imported values never switch servers. |
| Ordinary settings | Checked and added only when the setting has no saved value yet. `JELLYFIN_LIBRARY_ID` becomes **Libraries to use**. |
| Shared service accounts | Deezer, Qobuz and Spotify sign-ins are stored encrypted as Shared accounts, then tested. An account is switched on only when a check that needs the sign-in passed. Otherwise it stays off, and the reason says what happened: the sign-in was rejected or has expired, the service couldn't be reached, it limited requests, or it has no check. An example value from version 2's sample file, such as `your-deezer-arl-token`, counts as not set. |
| Personal service accounts | Last.fm and ListenBrainz sign-ins are attached only to the administrator who runs the import, and turned on only after a successful connection check. |
| Media-server identity | Taken from the verified signed-in administrator. Imported user IDs never grant access. |
| Spotify playlists | Each entry in `SPOTIFY_IMPORT_PLAYLISTS` becomes a playlist link for the importing administrator, linked to the media-server playlist named in the entry, with its schedule. It uses source order, including for songs already in that playlist, and keeps the songs that aren't in the source after the source's songs. An entry that lacks a Spotify account is listed for review instead. |
| Extension registries | Imported off, without fetching or installing anything. |
| Obsolete or unknown | Reported and left behind. |

The full list of recognised names is in `allstarr/Core/Configuration/LegacyEnvParser.cs`.

Old storage-engine, Redis/Valkey, mapping-file, cache-file, all-in-one and Compose-overlay settings are reported, not imported. Sorry, but hearts and manual match fixes that version 2 kept only in Valkey don't come over. The import does not turn an older database or cache into current data.

## Imported playlists

The first sync of each imported playlist starts about 15 minutes after the import, one playlist every two minutes. After that, each follows its old schedule, read as UTC. Until its first sync, a playlist shows only the songs already in the media-server playlist. The **Playlists** page lists it under its version 2 name and says when the first sync is due. A sync writes the songs you own into that playlist and takes out what the source has dropped; its name, description and cover stay as they are. Allstarr does this by itself, so switch off the schedule of Jellyfin's Spotify Import plugin if you used it with version 2. A playlist whose Spotify account did not pass its check, or whose old file had the Spotify import switched off, is imported paused, with the reason in the result. See [your playlists](deployment-profiles.md#your-playlists).

## Running the import again

- Importing again, with the same or a changed file, adds only what is still missing: settings that have no saved value, accounts for services that have none, and playlists that aren't linked yet. It never overwrites or duplicates anything. This is how a playlist that needed a Spotify account is completed after you connect one.
- When nothing is missing, the card says the settings were already imported, nothing changes, and Allstarr doesn't restart.
- Kept and downloaded songs that could not be read the first time are picked up when you import again.
- To change a value that was already imported, change it in the dashboard.

## Safety

- An empty value means "not set"; it never clears a saved setting.
- Saved settings and accounts win over imported values.
- A media-server type or address that doesn't match blocks the import; it never switches the active connection.
- An empty duplicate line doesn't erase an earlier value. The preview shows duplicate lines.
- A preview is short-lived and tied to the administrator session that made it.
- Secret values never appear in the preview, logs, jobs, audit records or command output.
- Personal Spotify access needs a current account connection; old shared credentials are not treated as a signed-in user.
- Old single sign-on values are shown for review only. Set up single sign-on yourself in **Settings → People and sign-in**.
- Sensitive values are always redacted in request logs; the old switch that turned redaction off is never applied.

## What import does not do

- It does not switch between Jellyfin and Subsonic.
- It does not copy media or provider-session volumes.
- It does not turn old mapping JSON or cache keys into matches.
- It does not keep the old "local tracks last" behaviour. The preview explains that source order now applies.
- Imported Shared accounts follow the normal household rules. They don't grant media-server library access or access to private playlists.
- It does not import other listeners' accounts. Each listener connects their own.
- It doesn't keep a rollback copy of the database. Keep the stopped version 2 backup until you've checked everything.
- It never edits the old `.env` file.

SquidWTF is retired, unfortunately, and nothing is chosen in its place, so please pick your services in **Sources → Services**. The setup guide's **Choose your sources** step asks whether to use the SpotiFLAC extension catalog, now published as [Mornye](https://github.com/mornyeapp/Mornye-Extension). **Yes, add this catalog** adds it and opens its list, where you install the services you want. The catalog address is `https://raw.githubusercontent.com/mornyeapp/Mornye-Extension/main/registry.json`. Other people make these extensions, not Allstarr, and each one shows what it may do before it's turned on. The old Apple all-in-one URL is left behind and points to the optional [Apple setup](apple-download-provider.md). Retired Spotify cache settings, old concurrency flags, Valkey settings, retired MusicBrainz sign-in fields and the old Jellyfin client username are reported, not copied.

## Original media

The preview lists audio under the old kept and download mounts, including nested kept folders. It reports identified files, files that need identifying, missing mounts, and skipped links or temporary cache folders. A preview doesn't change the database or the files. To stay quick, a preview checks at most 1,000 audio files or 5,000 files and folders in all. If there are more, it says so and its counts only cover the first part; the import job still works through every folder.

Applying the import queues **Import existing media** in Activity. The job checks each original file and records it where it is. It does not copy, move, retag or delete audio, create lyrics files, or import pending deletions. An interrupted job resumes and skips files already recorded. A file that changed is left alone and reported; if that happens, check the mounts and make a new preview.

Song IDs from services in version 2 file names are kept, so those files can play for the household without the old service account. Files that can't be identified stay protected without a guessed song. Library → Kept shows imported originals as read-only, with a download action. Existing lyrics files next to them still work. Removal and cleanup actions never delete or release an imported original.

Database backups keep the record of imported files, but the audio itself stays in its original mounts. Include those folders in any offline copy and keep their container paths. See [storage operations](storage.md#imported-version-2-media) before you move or roll back an upgraded installation.

## The media-server connection

The preview shows the active media server and whether it is already saved. Importing saves its type, address and verified identity only when none is saved. An old Jellyfin API key is checked against the importing administrator, then stored encrypted for that exact server. If the check fails, media-server access stays off for review; music apps keep working. **Settings → People and sign-in** then offers **Verify and restore access** while the old key is still available; see [media-server access](configuration.md#media-server-access).

New connection or access values take effect when Allstarr restarts after the import. After that, changing or removing old environment values does not replace the saved connection or imported settings.

Library selection, request logging, metadata-service and browser-access settings are imported too, checked by the same rules as the settings pages. Credentialed browser access needs explicit origins.
