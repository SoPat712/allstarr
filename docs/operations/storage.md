# Storage operations

Allstarr keeps its database, encryption key ring and managed music in one data folder. The database is SQLite at `/app/data/allstarr.db`, so you don't need a database container. Run one Allstarr process per data folder, and keep the folder on local disk: Allstarr refuses a database folder on a network filesystem such as NFS or SMB. A folder on a Windows drive counts as one too, because Docker only shares it into the container: keep it inside WSL, or set `ALLSTARR_DATA_PATH=allstarr-data` to use a Docker volume.

## The data folder

Compose mounts `./data` at `/app/data`, with or without `.env`. Set `ALLSTARR_DATA_PATH` to use another local folder or a named volume. An unchanged version 2 layout has no `/app/data` mount, so the data folder is `allstarr-v3` inside the old cache folder (`/app/cache/allstarr-v3`); see [imported version 2 media](#imported-version-2-media). The first version 2 Compose files had no cache folder either; there it is a hidden `.allstarr-v3` folder in the download folder (`/app/downloads/.allstarr-v3`), or in the kept folder when only that is mounted. Without any of these mounts, Allstarr won't start and asks you for a persistent folder at `/app/data`. The first startup creates the database and key ring.

| In the data folder | Contents |
| --- | --- |
| `allstarr.db`, `allstarr.db-wal`, `allstarr.db-shm` | Database and its live SQLite files |
| `keyring.json` | Keys for saved passwords, tokens and keys |
| `data-protection/` | Protection keys for dashboard and extension sign-ins and playback links |
| `.allstarr-storage` | Marker used to recognise a copied data folder |
| `downloads/`, `kept/` | Downloaded and kept music; songs played from services are cached in `downloads/cache/` |
| `extensions/` | Installed extension packages |
| `apple-upload/` | Optional staged Apple APK/APKM packages |
| `cache/` | Artwork, metadata and response caches, and temporary download and import space |
| `backups/` | Verified database-and-key-ring archives |
| `restore-pending/`, `pre-restore-*/` | A staged restore, and the files it replaced |

The key ring, download and kept folders can live outside the data folder through [container overrides](configuration.md#container-overrides). If you do that, remember to include those paths when you back up or move an installation. Optional Apple gateway and wrapper sessions remain in their own profile volumes.

The database also holds problem reports. They're included in backups and never sent to an outside service.

Your original media-server music is only ever read, never changed, unless you turn on [saving chosen lyrics to the song's file](lyrics.md#saving-a-chosen-version-to-the-songs-file), approve lyrics under [Library → Lyrics and covers](../user-guide.md#songs-without-lyrics-albums-without-a-cover), or replace a song yourself under [Library → Replace songs](#replaced-songs).

## Song cache and kept songs

**Settings → Storage and speed → Song cache** controls songs played from services:

- **Cache played songs** is on by default. Cached songs start faster next time.
- **Keep cached songs for (hours)** defaults to 72 hours after the last play. The size limit can remove songs sooner.
- **Maximum audio cache (GiB)** defaults to 2 GiB.

When the cache is full, the least recently used songs that nobody is playing are removed first. An hourly cleanup removes songs past their age. **Library → Cached** lists cached songs and links to these settings.

Turning **Cache played songs** off stops caching ordinary playback; requested downloads then go to Kept. It doesn't keep every played song, though.

Hearts, **Keep** and retained playlists protect their own copies in Kept, whatever the cache does. **Stop keeping** removes only your own Keep. When the last reason to keep a song goes away, its copy is deleted after 24 hours. An administrator's **Delete kept copy…** in Library → Kept deletes the household copy without that wait. Its confirmation lists what still refers to the song; hearts and playlist entries stay, and the song streams again when played. Kept music isn't in database archives, so back it up separately.

## Audio capacity and cleanup

These limits apply to new work as soon as you save them.

| Setting | Where | Default | Range |
| --- | --- | --- | --- |
| Maximum audio cache (GiB) | Song cache | 2 GiB | 1 to 1024 |
| Provider streams per listener | Speed | 6 | 1 to 64 |
| Concurrent media conversions | Speed | 2 | 1 to 16 |

The audio limit covers finished cache files, songs still filling, and temporary read-ahead for original downloads. It is separate from the metadata, artwork and response caches. Two listeners asking for the same song from the same account and quality share one download.

A listener's stream limit counts opening and active service streams, including downloads, seeks and HLS segments. Media-server streams don't count.

A song you keep, heart or add to your library is first downloaded into `cache/download-workspaces` in the data folder, then copied to where it belongs. The download stays there for a week after its job ended, or longer while an addition, a check or a kept song still needs it, and is then removed. The working copies of an addition that failed go after the same week. This happens with **Cache played songs** off too. If you resume a stopped addition after that, songs that never made it to your library may be downloaded again.

Cache cleanup never removes songs that are being played, kept songs, downloads, your media server's files, files it doesn't recognise, changed files or symbolic links. Older cache files without a verified owner stay readable and still count towards the limit. Please don't delete unfamiliar files to free space; raise the limit or use the cache controls under **Advanced: cache times, file checks and cleanup**.

When stream, conversion or cache capacity is full, Allstarr answers HTTP 503 with `Retry-After: 5`. This just means Allstarr is busy locally: it doesn't count as a service failure, and it frees up as other responses finish. A cache that stays full is reported as needing a higher limit.

## Backups

Set up backups in **Settings → Backups**.

| Setting | Default |
| --- | --- |
| Daily backups | On |
| Backup time (your time) | 03:00 UTC, shown in your time zone |
| Daily copies | 14 (1 to 90) |
| Weekly copies | 8 (0 to 52) |
| Manual copies | 10 (1 to 1000) |
| Backup folder | Empty: the data folder's `backups/` |

The status card shows the last verified backup, its size, the next run and any failure. **Back up now** queues the work; it isn't done until the status says so. Work survives a restart, and overlapping requests don't start a second backup. A missed schedule runs once after recovery. Schedule changes apply without a restart.

Each backup is a private ZIP with a consistent database snapshot, the key ring, the `data-protection/` keys, the installed extensions and a manifest with checksums. The data-protection keys protect extension sign-in sessions; without them, a restored server can't read those sessions. Creating it checks the database and keys; downloading it checks the checksums again. Please keep downloaded archives private: the database and key ring together unlock saved credentials, and the data-protection keys add nothing a holder of the key ring couldn't already reach. The extensions take up to 512 MiB, the ones in use first, and an extension whose files are missing or damaged is left out with a line in the log. Backups do not include music, caches, deployment files, extension sign-in sessions or optional service volumes.

Retention keeps the newest backup from each of the last 14 UTC days and 8 ISO weeks, plus the 10 newest manual backups. One file can count as both daily and weekly. Cleanup deletes only backups Allstarr made and that are unchanged; it keeps damaged or changed files, unrelated files and backups from earlier versions.

### Back up to synced storage

To keep backups on synced storage, mount its local folder into the container, then enter that existing absolute container path as **Backup folder**. Set up the sync outside Allstarr, and protect the remote copy as carefully as you would the key ring. A missing or replaced mount is reported as a backup failure; Allstarr never falls back to another folder. Keep the live database on local disk.

For example, after creating the host folder with private permissions, add a bind mount to a Compose override:

```yaml
services:
  allstarr:
    volumes:
      - type: bind
        source: /absolute/host/backup-sync
        target: /backup-export
        bind:
          create_host_path: false
```

Recreate the container, then save `/backup-export` as **Backup folder**. I use the long syntax here because it stops Compose from silently creating a missing host folder; see [Docker's bind-mount options](https://docs.docker.com/reference/compose-file/services/#long-syntax-5).

## Restore a backup

In **Settings → Backups**, choose **Restore…** on a saved backup, or pick a backup ZIP under **Restore from a file**, and confirm **Restore on restart**. A saved backup is restored on the server itself, so nothing goes through your browser. A file you upload can be up to 16 GiB, with at most 64 GiB of expanded database; while it arrives, it waits in `cache/temporary/` in the data folder. Allstarr checks the archive, its schema history, the database and the keys, then stages the files in `restore-pending/`. Nothing changes until you restart Allstarr, with **Restart now** on the same page or from Docker. The restore needs free disk space of about three times the database while it runs, since the current database is kept beside the restored one. While a restore is pending, no other backup or restore can start.

On restart, Allstarr moves the current database and key ring to a private `pre-restore-*` folder, then installs the staged pair. It adds the backup's data-protection keys to `data-protection/` beside the ones already there and never removes a key, so sessions saved before or after the backup stay readable. I'd keep the `pre-restore-*` folder until you've checked accounts, playlists and settings; backup retention never removes it. Installed extensions come back with the permissions you gave them; one that's already in place stays as it is, and one whose files don't match the backup's checksum is skipped with a line in the log. Caches and music are not part of a restore.

Backups made by earlier versions, and the ones Allstarr saves before an update, have no extensions, and most have no data-protection keys either. After restoring one onto another server, or onto a data folder that lost `data-protection/`, each extension's saved sign-in can't be read. Allstarr then treats that extension as signed out: it logs `session.load-failed` once in the extension's log, moves the file aside as `signed-session-*.protected.unreadable-<time>`, and the dashboard asks for a new sign-in (automatic sign-in runs where it is on). Other sources, searches and playlists keep working. The moved file is still readable with the original keys, so only delete it once the extension is signed in again.

If the restore is interrupted, it is retried at the next restart. If it fails, storage stays unavailable with `restore_application_failed`; fix the disk or permission problem and restart again. While you recover, keep the database and key-ring paths unchanged, and please don't remove pending files or swap individual files by hand: the database and key ring must stay a matching pair. A key ring on a read-only mount can't be replaced, and restore paths must not be symbolic links.

## The key ring

The key ring is `keyring.json` in the data folder unless `Secrets__KeyRingPath` points elsewhere. First startup on an empty database creates it with private permissions. Startup never overwrites an existing key ring.

Always keep the key ring with every copy of the database. Without it, saved credentials can't be read. If encrypted credentials exist but the key ring is missing, restore the original key ring: Allstarr leaves those credentials unavailable and keeps music apps working, rather than making a new key that would lock them out for good.

## Offline folder backup and restore

A complete copy of the stopped data folder is the full backup: database, key ring, sign-in keys and music. With the default layout:

```bash
docker compose stop allstarr
sudo cp -a ./data ../allstarr-data-backup
docker compose up -d --no-deps allstarr
```

Use a new destination each time. Copy with permission to read every private file (`sudo cp -a` for root-owned Docker data), and keep the permissions. Check that the copy includes the database and its `-wal` and `-shm` files, the key ring and the music. Copy deployment files, outside music folders and optional Apple volumes separately; stop each optional service before copying its state.

To restore, stop Allstarr, set the current folder aside, and put the verified copy back at the configured host path. Use the same image version and container paths. Start only one installation, then check readiness, accounts, playlists, settings and playback. Never copy or replace the live database file by file, please.

To roll back to an earlier image, restore the folder backup made before the upgrade, then start that image. Never run an older image against a database a newer version has migrated.

No folder backup? When an update has to change the database, Allstarr first saves a normal backup of it in the backups folder; the log says `Saved a backup from before the update` with its name. Stop Allstarr, move `allstarr.db`, `allstarr.db-wal`, `allstarr.db-shm` and `keyring.json` out of the data folder, unpack `allstarr.db` and `keyring.json` from that ZIP into their place, and start the earlier image. Whatever changed since the update is gone then. Allstarr keeps the backup from the last such update only, and skips it with a warning when the disk has less than three times the database's size free. See [deployment and rollback](deployment-profiles.md#backup-restore-and-rollback).

## Verifying a copied folder

Keep the container paths unchanged when you move data, especially `/app/kept` and `/app/downloads` in an upgraded version 2 installation. Copy the whole stopped folder, including `.allstarr-storage`, the SQLite files and the key ring. Don't edit the marker.

At startup the same image recognises the copy and queues **Verify saved files** in Activity. Health checks and music apps keep working. Each saved file is checked against its recorded contents before Allstarr trusts its new location; other queued work resumes afterwards. Missing, changed or linked files stay unavailable for review while the rest stay usable. Verification never adopts other files and never changes audio or lyrics.

If a file needs review, restore its original bytes and path, then choose **Verify saved files** under **Saved-file verification** in Settings → Storage and speed → **Advanced: cache times, file checks and cleanup**. Follow progress in Activity. Keep the original stopped installation until verification and playback pass.

## Database readiness

At startup Allstarr turns on SQLite write-ahead logging, applies pending migrations and runs an integrity check before storage is ready. The check reads the whole database, which takes a while when it's large, so after a clean stop Allstarr only repeats it once a week. After a crash, a power cut, an update that changes the database or a restore it always runs. An unknown schema version or a damaged database leaves stored features unavailable while music apps keep reaching the media server. Startup never replaces damaged data or switches to another database.

### Consistency checks

Foreign keys and triggers guard most stored ownership. A separate set of read-only consistency checks looks for states they can't rule out: work that still says it is running after its job ended (library additions, playlist syncs, history imports, download pacing turns), jobs stuck running or ignoring a cancel, service names no registered service or installed extension uses, download records whose account belongs to another service, references to merged recordings, and references no foreign key enforces. The checks live in `allstarr/Core/Storage/Invariants/`; each reports a count and a few row ids, never personal values.

An administrator can run them on a live deployment with `GET /api/admin/diagnostics/storage-invariants`. To check a copy of a data folder without starting Allstarr on it, point the opt-in test at the copied database; it opens the file read-only and measures ages from the newest job change in the file:

```bash
ALLSTARR_INVARIANTS_DB=/path/to/copy/allstarr.db dotnet test allstarr.Tests/allstarr.Tests.csproj -c Release \
  --filter "FullyQualifiedName~StorageInvariantReportTests" --logger "console;verbosity=detailed"
```

## Event log and job retention

Activity history is trimmed in the background so the database doesn't grow with listening time. Set it in **Settings → History and scrobbling**. Changes restart Allstarr.

| Setting | Default | Range |
| --- | --- | --- |
| Activity retention days | 30 | 1 to 3650 |
| Maximum activity rows | 250000 | 1000 to 5000000 |
| Job history retention days (under Advanced) | 7 | 1 to 3650, never longer than activity retention |
| Activity cleanup interval in minutes (under Advanced) | 360 | 5 to 10080 |
| Activity cleanup batch size (under Advanced) | 1000 | 100 to 10000 |

Each playback progress report is a short job. Finished jobs, their history and the extensions' logs are removed once they pass the activity retention age. What another record still depends on stays: an import with its events, and the last job of a kind Allstarr would otherwise do a second time. A cleanup pass also runs at startup. The database file doesn't get smaller, but the space is used again before it grows.

After a restart, jobs that were interrupted are queued again with the same retry budget. A job interrupted five times in a row without finishing is marked failed (`worker_interrupted_repeatedly`), so work that crashes Allstarr can't loop forever. Up to four jobs run at once.

## Adding songs to the media server library

Approve a writable Jellyfin music folder in **Settings → Library → Where added songs go**, then use **Add to library** on a song, or **Library → To library**. If Jellyfin and Allstarr see the folder under different paths, map the media-server path to its path inside the Allstarr container. Approval rejects symbolic links and checks write access. `Promotion__AllowedBase` is an optional [container override](configuration.md#container-overrides) that limits where added songs may go; it is not needed.

Library permissions and approval apply to each request and again while the work runs. Quality checks can pause a run for review. Adding never changes the files that are already there. Back up approved library folders separately from database archives.

An addition copies each song into the hidden `.allstarr-staging` folder of the library folder, checks it, and moves it into place only when every song of the batch is ready, so the media server never scans half an album.

Jellyfin is then asked to look only in the folder the songs went into: the album's, or the artist's when the album is new. It usually shows them within a couple of seconds, however big your library is. When Jellyfin doesn't know the folder yet (a new artist), turns the request down, or doesn't show every song within 10 seconds, Allstarr has it scan the whole music library those songs went into. That takes longer the more music you have. An addition spread over more than 20 folders goes straight to that scan. Either way, a song only counts as added once Allstarr finds it in Jellyfin.

### Duplicate songs

Administrators use this from **Library → Duplicates**; see the [user guide](../user-guide.md#duplicate-songs).

`GET /api/admin/library/duplicates` lists songs the library holds more than once, found by ISRC, MusicBrainz recording, identical audio, or title, artist and length within two seconds. Another part, a live take, a remix or edit, another disc or track of the same album, and one file seen twice (one item, one file on disk, or the same artist, album and file name under two mounts) are never duplicates. The first copy in each group is the one kept: the copy a playlist uses, then one someone chose, then the best format, then the album over a single, then the library's own file over Allstarr's.

Only copies Allstarr placed can be acted on. `POST …/duplicates/{key}/quarantine` moves them, with their lyrics sidecar, to `.allstarr-quarantine/<id>/` inside the same library folder, where media servers do not look; nothing is deleted. Playlists, matches, plays and hearts move to the kept copy. What kept the held file as Allstarr's (the addition that placed it, hearts) moves to the kept copy when Allstarr placed that one too, and is let go when the kept copy is the media server's own file. Every other copy is listed with its path and what to do by hand. `GET …/duplicates/quarantine` lists held copies and `POST …/duplicates/quarantine/{id}/restore` puts one back where it was, with what kept it, refusing when another file has taken its place. Delete held copies yourself once you no longer want them.

### Damaged files

Every library song that is played has its file read once in the background, one at a time and at the lowest priority, waiting while playback is busy converting. A mounted music folder is read directly. Otherwise the original file is fetched from the media server into `cache/file-checks` in the data folder, checked, and deleted. A file over 1 GiB isn't fetched and stays unknown until it changes, and a fetch stops when it would leave the disk under 512 MB free; a file in a mounted folder has no size limit. For a fetch, the listener's stored sign-in is used on Subsonic and the server's access on Jellyfin. Files are only ever read. The result is kept with the file's size and modification time, so a file is read again only when it changed.

A file counts as damaged when audio is missing inside the song, or when it ends at least a second before the length its own headers give:

| Format | Counts as damage | Stays unknown |
| --- | --- | --- |
| FLAC | A jump between the sample numbers of two good frames; a frame that fails its own checksum counts as missing | A length that is too long on a file that ends in a whole frame, as after trimming without re-encoding |
| AAC and ALAC in M4A | Frames the file's index lists that don't decode, or audio data cut short | Files without an index |
| MP3 | Unreadable bytes between frames, when the frame count in the header is short by about as much | Unreadable bytes in a file without a frame count |
| Opus and Vorbis in Ogg | Numbered pages missing between two good ones | A cut end, since the file doesn't say how long it is |
| WAV and AIFF | Less audio data than the header says | Everything inside the audio, which has nothing to check |

Other formats are never marked. Neither are tags after the audio, encoder delay, cover art or a decoder's warnings.

`GET /api/admin/library/damaged-files` lists the damaged files with their paths, for administrators. `POST …/damaged-files/{id}/check` reads one again, and `POST …/damaged-files/{id}/hide` marks one as `hidden` in the list until the file changes or `POST …/damaged-files/{id}/show` brings it back.

### Replaced songs

Administrators use this from **Library → Replace songs**; see the [user guide](../user-guide.md#replacing-a-song). It works with Jellyfin only, on songs whose file Allstarr can reach and write to, in a music folder set up under **Settings → Library**.

Picking a version only downloads it, into the data folder. It has to decode from start to end, then gets its tags, cover and lyrics there. Your file isn't touched until **Replace my file**, and nothing is swapped when it changed since you compared the two. Then:

1. The new file is copied next to yours under a hidden name that media servers skip, and checked.
2. Your old file and its lyrics file move to `.allstarr-quarantine/<id>/` in the same music folder, where media servers don't look.
3. The new one takes the old one's name, with its own ending when the format differs (`.flac` for `.mp3`). A media server sees a new ending as a new song, so Allstarr moves playlists, plays and hearts over once the library lists it. The song goes back to the same place in every listener's playlists. When Jellyfin can't say which playlists it is in, nothing is swapped.

If Allstarr stops in the middle, it finishes or takes back the swap when it starts again. **Put my old file back** undoes it. **Delete the old file** removes it from the holding folder for good, and only that can't be undone. Held files take up space and aren't in the database backup.

`GET /api/admin/library/replacements` lists them for administrators, with both files' format, length and codes. `POST /api/admin/library/replacements` starts one, and `POST …/{id}/replace`, `/undo`, `/retry`, `/discard` and `/delete-old` do what the buttons do. `GET …/file?track=` says what a library file is, and `GET …/sound?provider=&song=` what a source says it would send; its `sound` is null when the source only tells once the song is fetched.

## Imported version 2 media

A version 2 installation started with its unchanged Compose file uses this layout:

| What | Where in the container |
| --- | --- |
| Database, key ring, backups and song cache | `/app/cache/allstarr-v3` (the data folder) |
| Original kept and downloaded files | `/app/kept` and `/app/downloads`, left where they are |
| New kept songs | `/app/downloads/kept/Allstarr` when version 2 already kept songs in `/app/downloads/kept`, otherwise `/app/kept/Allstarr` |
| New downloads | `/app/downloads/Allstarr` |

Without a kept mount, new kept songs always go into `/app/downloads/kept/Allstarr`. A media server already watching the folder version 2 kept songs in sees new songs. Originals are never renamed, moved, retagged or deleted, and Allstarr adds no lyrics files beside them. See [legacy import](legacy-env-import.md#original-media).

The old cache folder now holds the database and key ring. Don't empty or delete it, and include it in every backup. Keep using it, too: if you add a `/app/data` mount to an upgraded installation, Allstarr refuses to start and tells you to remove the mount, because moving an upgraded installation to a new data folder unfortunately isn't supported yet.

Database backups include the record of which files Allstarr owns, but not the audio. When you move such an installation, copy the stopped cache folder and every original media folder, and keep the same container paths. Hang on to the stopped version 2 backup until the upgrade is verified.
