# User guide

Allstarr has two parts:

- **Music apps** connect to the Jellyfin or Subsonic port, normally `5274`. You listen there.
- **The dashboard** runs on port `5275`. You use it to connect services, import playlists, review matches, find mixes and change settings. It is not a music player.

The first half of this guide is for everyone. The second half, [For administrators](#for-administrators), covers sources, settings, adding songs to the library, backups and health.

## Sign in

Open the dashboard and sign in with your media-server username and password.

- **Keep me signed in** keeps you signed in on that browser for longer. See [dashboard access](operations/webui-access.md) for the session lengths.
- If your administrator set up single sign-on, choose **Continue with** and your provider's name. See [OIDC login](operations/webui-access.md).
- On a Subsonic server, **Let Allstarr manage my playlists** lets Allstarr create and update playlists for you. It starts unchecked. You can turn it on later; see [Allow playlist editing](#allow-playlist-editing).

## Find your way around

The sidebar shows **Home**, **Library**, **For you**, **Sources**, **Activity**, **Settings** and **Report a problem**. Your name in the sidebar opens your **Listening settings**. On a phone, Home, Library, For you and Activity sit at the bottom, and **More** holds Listening settings, Sources, Report a problem and, for administrators, Settings.

Listeners and administrators see different parts:

| Page | Listeners | Administrators also get |
| --- | --- | --- |
| Library | Playlists, Smart playlists, Matches, To library, Better copies, Wanted, Import | Cached, Kept and Duplicates, artist matches in Matches, and any listener's wanted songs |
| Sources | **Available services** and **My accounts** | Every account, shared accounts, extensions and checks |
| Activity | History and Plays | Jobs, Tasks, Reports, and an **Everyone** view of household work |
| Settings | Listening, Appearance, Adding to the library, Alerts | Every household and server setting |

Pages update on their own when something changes, including changes made in another tab. Unsaved edits in a form are kept.

## Connect your music app

Your settings show what a music app asks for. Open **Listening settings** (your name in the sidebar; on a phone, **More → Listening settings**) and find **Connect a music app** at the bottom. Administrators find the same card in **Settings → Apps**. It shows the server address your administrator set and your username. Use **Copy** next to each, then sign in to your app with your usual media-server password. If the address is empty, ask your administrator for it; typing one there only changes what you copy. On Jellyfin, **Open web player** opens the player in your browser.

Which apps work depends on whether this Allstarr serves Jellyfin or Subsonic:

| App | Platform | Jellyfin | Subsonic / OpenSubsonic | Setup help |
| --- | --- | --- | --- | --- |
| Finer Player | iPhone | Yes | — | — |
| Musiver | Mobile | Yes | — | — |
| Feishin | Desktop | Yes | Yes | [Feishin](https://github.com/jeffvli/feishin) |
| Finamp | Android and iOS | Yes | — | [Finamp](https://github.com/finamp-app/finamp) |
| Jellyfin Web | Web browser | Yes | — | **Open web player** on the card; [project](https://github.com/jellyfin/jellyfin-web) |
| Tempo | Android | — | Yes | [Tempo](https://github.com/CappielloAntonio/tempo) |
| Symfonium | Android, paid after a trial | Yes | Yes | [Jellyfin setup](https://docs.symfonium.app/wiki/providers/jellyfin-media-provider-configuration/) or [Subsonic setup](https://docs.symfonium.app/wiki/providers/subsonic-opensubsonic-media-provider-configuration/) |

Steps for each app:

- **Finer Player** and **Musiver**: add a Jellyfin server with the address, then sign in. Your imported playlists and mixes are under Playlists.
- **Feishin**: open **Manage servers**, add a server and choose Jellyfin or Subsonic. Enter the address, your username and your password.
- **Finamp**: add a Jellyfin server with the address, sign in, then choose your music library.
- **Jellyfin Web**: choose **Open web player**, sign in and open your music library.
- **Tempo**: add a Subsonic server with the address, sign in, then refresh your library.
- **Symfonium**: add a Jellyfin or Subsonic / OpenSubsonic media provider, enter the address, your username and your password, then sync the provider.

For a first listen, play a song, seek ahead, heart it, add it to a playlist and try an offline download. A download or offline cache belongs to that app; check it plays with the device offline before you travel. App-specific limits are in [client compatibility](operations/client-compatibility.md).

## Search and play

Your music apps show your own library as usual. Songs from connected services appear in search, in playlists you import, in mixes and in your favorites. They do not appear when you browse your media-server library.

- Songs from outside your library are marked **[A]** and explicit songs **[E]**. You can turn either marker off in [Listening settings](#listening-settings).
- Paste a Spotify, Apple Music, Deezer, Qobuz, Tidal or YouTube Music link to a song, album or artist into search in any app to find exactly that. A song from a service your household doesn't use is found on one it does, by its ISRC or by its title, artist and length.
- When a song exists in your library, it plays from there. Otherwise Allstarr plays it from a connected service. If the first source is slow to start, Allstarr also tries the next one and keeps whichever starts first.
- Each service has a **Use this source** switch on its page in **Sources**: **On** (used automatically), **Manual only** (shown in search and matching for you to choose, never used on its own), or **Off**. **Follow** uses the household setting.
- Services can rate-limit requests or ask for verification. If a song won't play, try again in a few minutes or pick another source, and [report it](#report-a-problem) with the song and app version if it keeps failing.

A few built-in sources need no account:

- **Monochrome** is an account-free streaming source. It is separate from the **Tidal** source, which needs your own Tidal account.
- **ArtistGrid** lists individual versions from artist trackers, such as leaks and alternate takes. It is **Manual only** by default. Search for the artist's name and an optional song title, then pick the exact version in a match.

How playback picks a source, and what `[A]` titles mean in each app, is in [client compatibility](operations/client-compatibility.md).

## Library

**Library** has Playlists, Smart playlists, Matches, To library, Better copies, Wanted and Import. Administrators also see Cached, Kept and Duplicates; see [Cached and kept songs](#cached-and-kept-songs) and [Duplicate songs](#duplicate-songs).

### Playlists

Choose **Import playlist** to bring a playlist into your apps. Nothing changes on the service.

1. **Choose.** Under **Paste a link**, paste a public playlist link, such as a Spotify or ListenBrainz playlist. No account is needed. Under **From my accounts**, pick playlists or **Liked Songs** from your connected accounts. **Other playlist sources** has more options: a public playlist by link, **Browse a Spotify user** to pick one of a public profile's playlists, and Last.fm **Loved tracks**, **Top tracks** or **Similar tracks** from your own Last.fm account. Under **Charts**, follow a public chart with no account: Deezer's overall and genre charts, its chart playlists per country (such as Top Worldwide or Top France), and Apple Music's most-played songs per storefront. Filter by **All**, **Deezer** or **Apple Music**, or search by name. A chart starts on **Keep in sync**; a followed chart is a feed and updates on its schedule like any synced playlist.
2. **Options and review.**
   - **Import once** takes a snapshot and ignores later changes. **Keep in sync** checks for changes on the schedule you pick: **Every hour**, **Daily at 3:00 AM** or **Mondays at 3:00 AM**. For ListenBrainz generated playlists, **Follow newest edition** keeps the link on the newest one.
   - **New playlist** creates a playlist in your apps with the source name. **Existing playlist** keeps the playable songs in a playlist you already manage. Allstarr never takes over a playlist just because its name matches.
   - **Keep downloaded copies** saves permanent copies of the external songs Allstarr can download. It is off by default. Songs in your library are already permanent.

**Import playlist → From a file** brings in a playlist saved as a file, up to 2 MB: a CSV, TSV or text file (such as Exportify's Spotify CSV, any table with a header row, or one `Artist - Title` per line), an M3U or M3U8 playlist, or JSON (including Allstarr's own export). Allstarr reads the file and shows the songs it found before anything is imported. For a table, check which column holds the title, artist, album, length, ISRC and link under **Columns**, and change any it guessed wrong. Lines that name no song are left out. Name the playlist and choose **Import playlist**: it is imported once as a new playlist, and its songs are matched like any other import's.

After the import, unsure songs wait in [Matches](#matches), and songs with no match show as not playable in the playlist's details. Through Allstarr, your apps play the playlist with its service songs. The copy stored in your media server holds only songs from your library, so it still works when opened without Allstarr.

Open a playlist for its songs and details. Its **Actions** menu has:

- **Update now** to check the source for changes, and **Refresh source**.
- **Export playlist…** to download the playlist's songs in order as **M3U8** (a playlist file music players open), **CSV** or **JSON**. A playlist can be exported once its first update has finished.
- **Export missing songs as CSV** or **as JSON** to download the songs with nothing to play, in source order.
- **Edit settings** for the schedule and sync options, and **Pause** to stop automatic updates.

**Remove from apps**, at the bottom of a playlist Allstarr keeps in sync with Jellyfin, stops syncing and removes the playlist from your music apps. The source playlist, your matches and your settings stay. The confirmation lists songs you added yourself in Jellyfin. **Undo**, or importing the same playlist again with **Keep in sync**, brings it back with its name, artwork, order and your added songs.

When a sync removes songs, it removes only songs it added. Songs you added yourself stay.

Who can see an imported playlist follows your media server's playlist permissions. Each listener plays external songs through the accounts available to them, so a song can be playable for one person and not another. Change sharing in your media-server app; Allstarr does not keep its own share list.

#### Allow playlist editing

To reorder or remove songs in your media-server playlists, Allstarr needs your permission.

- **Jellyfin:** in **Sources → My accounts**, **Playlist editing in Jellyfin** shows whether you allowed it. Choose **Allow editing** and enter your Jellyfin password once. Allstarr keeps a sign-in token, never your password. **Remove** takes it away. Without it, Allstarr uses the household fallback an administrator set up, if any.
- **Subsonic:** in **Sources → My accounts**, **Playlist management** works the same way. Choose **Allow playlist management** and enter your Subsonic password, or **Revoke access** to stop future writes. Reading playlists keeps working either way.

### Smart playlists

**Smart playlists** keeps playlists that choose their own songs from rules you write, such as "hearted, and last played more than 90 days ago" or "genre contains rock, year 1980 to 1989, version isn't live". **New smart playlist** opens the editor; with none yet, **Forgotten hearts**, **Recently added** and **Most played** start from ready-made rules.

- **Rules** test a song's title, artist, album artist, album, genre, year, length, the date it was added, your plays, when you last played it, whether and when you hearted it, explicit lyrics, where it comes from (your library or a service) and its version (live, remix, acoustic…). **Match** chooses whether a song needs all of the rules or any one of them. A **Playlist** rule takes in or keeps out the songs of another smart playlist.
- **Order and size** sorts the songs (shuffled changes once a day) and keeps the first ones up to a limit; with no limit a playlist holds up to 1,000 songs.
- The **Preview** below the rules shows how many songs match now and the first 50, and changes as you edit. A song you marked **Never** stays out.
- **Designed mix** makes a fresh mix of 10 to 100 songs every day or on one weekday, at an hour you choose, from shares of sources: artists you follow, similar artists, rediscoveries, hearted songs, your most played lately and songs you haven't played. Rules then only keep songs out and are never loosened; when too few songs fit, **Widen the sources** borrows from the other sources.

Songs come from your libraries, and from service songs you hearted or played. A smart playlist is worked out again when you save it, when your apps next list your playlists after you play or heart songs or the library changes (at most every 5 minutes), and once a day; **Refresh now** does it at once. With **Show in my apps** on, Jellyfin and Subsonic apps list it as a playlist you can play but not change there; this switch doesn't depend on the household setting for adding mixes. Smart playlists are yours alone; up to 50 per listener.

### Matches

**Matches** shows how each song from your imported playlists plays. Use the filters **Needs a look**, **Matched by Allstarr**, **Chosen by you**, **Rejected** and **All**, or search by song, artist, album or playlist.

Open a song to compare it with what plays, then:

- Pick another candidate under **Other choices**, or use **Search for another version…** to search your library and services, including **Manual only** sources. Then choose **Use** *service* **version**. Administrators can save it **For me** or **For the household**. A personal choice wins over a household choice, which wins over automatic matching.
- **Nothing fits** rejects the current candidates.
- In the **More** menu: **Rematch**, **Wrong lyrics?** and **Report a problem**.

Choose **Select** to act on several songs at once. **Rematch all** re-runs automatic matching for every song; your own choices and rejections stay. Saved choices survive playlist refreshes and restarts.

Allstarr accepts a match on its own only when it is confident both are the same recording. A different version, such as karaoke, instrumental, a cover or a DJ-mix excerpt, is not accepted on its own. Among good matches, a song in your library wins; otherwise the streaming order in **Settings → Music sources** decides. How matching scores songs is in the [architecture overview](architecture/overview.md).

### To library

**To library** follows songs and albums being added to your media-server library. Filter by **Active**, **Needs a look**, **Added** or **All**.

You can start an addition with **Add to library…** in a mix song's menu (administrators can also start one from Kept). If you need approval, your request shows under **Waiting for approval** until an administrator approves or declines it; **Cancel request** withdraws it. Your own file naming and quality choices are in **Settings → Adding to the library**. Administrators set up the folder; see [Adding to your library](#adding-to-your-library).

When the household sets an allowance, **Your allowance** at the top shows how many additions and how much storage you have used in the window, and when room frees up once it is used up. An addition past your allowance waits under **Waiting for your allowance** and starts by itself when there is room; **Cancel** withdraws it. A song whose download waits its turn on a paced service account says when it starts.

### Wanted

**Wanted** lists the songs Allstarr is still looking for: songs in your playlists that no service has or can play right now, and songs a library addition could not add. They are grouped by playlist, with library additions last, and **All**, **Not found**, **Needs a look**, **Can't play** and **Adding stopped** narrow the list by why each one is there.

Allstarr tries each song again by itself: at once, after 4 hours, a day, a week, then every week. A turn that falls due while a service is failing waits an hour for it instead of counting as a try, and the song says what it is waiting for. **Try now** asks again straight away. Open a song to see why it is wanted, how often it was tried, when it was first seen, last tried and is next tried, and a link to its playlist or addition. Administrators can choose a **Listener** to see and retry that person's wanted songs.

### Import

**Import** (**Bring your music**) moves a Spotify or Apple Music collection into Allstarr. Nothing changes in Apple Music or Spotify.

1. Pick **Apple Music** or **Spotify** and your connected account. Connect one first in **Sources** if needed.
2. Under **Choose what to bring**, pick **Liked Songs** (Apple Music: **Library songs**), **Playlists**, **Albums** and **Artists**. Liked songs become hearts, albums are hearted, and artists are hearted and followed in **New releases**. **Make playlists in** your media server puts each playlist in your apps. **Choose individual collections** lets you pick single playlists and mark each **Keep in sync**.
3. Choose **Start import**. Matching runs in the background and shows in Activity. Review only the unsure songs, then see what came over under **Done**.

**Stop moving** stops an import; anything already moved stays.

## For you

**For you** is private to your account. It has five tabs.

### Mixes

**For you** shows your mixes: **Made for you**, **Moods**, **Your mixes**, **From your services** and a shelf of **New releases**. Mixes refresh every morning. Made for you also holds a mix for this time of day (**Your Mornings**, **Your Afternoons**, **Your Evenings** or **Your Late Nights**, rebuilt as each part of the day begins), **This Week in** an earlier year once that week holds enough of your listening, and **Your** year: your most played songs of the year from December, and of the year before until then. **Long Lost** brings back songs you played often, and hearted songs you played before, once you haven't played them for six months. **Together with** another listener appears once you have both agreed to share a mix; each song says whose pick it is, and either of you can stop sharing at any time.

- Open a mix and turn on **Show in my apps** to see it as a playlist in your music apps. **✓ In your apps** confirms it. **Manage in Playlists** removes it. "Your admin hasn't allowed adding mixes" means an administrator turned this off for the household.
- **Update now** refreshes a mix. Its last songs stay available while it refreshes, and a failed refresh keeps them.
- Playlists a connected service suggests appear under **From your services** before you add them. Allstarr looks for their songs on your services in the background, a few at a time, so a newly suggested one can take a while to fill.
- **Start a mix** builds your own mix around a song or artist. It appears under **Your mixes**.
- Each song's menu has **More like this**, **Not for me**, **Don't play this artist** and **Add to library…**.
- **How this mix is made** explains the recipe: which plays it used, how many songs it looked at, how many it kept, and how many came from your music versus your services.

Each recipe draws on your own listening and fills from your services when it runs short. Mood mixes (Chill, Focus, Workout, Party and Sleep) use sound analysis when your administrator has connected AudioMuse, and song tags otherwise; each needs 25 fitting songs to be ready.

### New releases

**New releases** lists new music from artists you follow. Use **Follow more artists** to find artists, or the menu for **Follow my top artists** and **Follow artists from my hearts**. Filter by **Albums**, **EPs** or **Singles**. Open a release for **Add to apps** or **Dismiss release**. Just Dropped collects new releases every Friday.

The list stays short: deluxe, clean and remastered editions of a release are shown once, under the standard edition (open **other editions** on its card to see them); a single whose songs you already have on an album or in your library is left out; and live, remix and compilation releases are left out unless the household turns them on with the `Releases:IncludeLive`, `Releases:IncludeRemixes` and `Releases:IncludeCompilations` settings.

Each followed artist uses the household rule until you give it its own. In **Following**, choose **Rule** beside an artist to have new releases only listed or also added to your library, which kinds are added (albums, EPs, singles), and whether live recordings, remixes and compilations are included. The preview shows which of the artist's releases from the last year the rule would add or list, and which it would skip and why. Adding starts when you save; releases already out aren't added.

**Labels** follows record labels: search MusicBrainz for a label, and its official releases from the last two months join the inbox. Labels are checked once a day.

**Coming up** lists announced releases from artists you follow, with their day, or only their month while the day isn't announced. Turn on **Add when it's out** to have a release added to your library once it's out. **Subscribe in your calendar app** gives a private calendar address of these releases to copy into your calendar app; **Make a new address** stops the old one working.

### Your taste

**Your taste** shows what Allstarr has learned from your listening. Under **Steer your mixes**, tap a style or artist to hear more or less of it, **Today only** or **Until I change it**, or hide it. **Private listening (pause learning)** stops learning without losing what it knows; plays while it is on stay in your history, and so in smart playlist rules, but don't shape your mixes, taste or Recap. Under **Mix rules**, **Playlists that count** lets you leave a playlist out the same way (sleep, children's or party music): its songs stay in history but don't count toward mixes, taste or Recap, wherever you play them. Christmas and other seasonal songs stay out of mixes outside 15 November to 6 January; choose **Only in season** from a song's menu in a mix if the rules miss it. **Mixes together** turns on a shared mix with another listener; it is made once you have both agreed. **Reset taste** starts again. **See the details** shows recent (**Lately**) and long-term (**Usually**) preferences.

### Recap

**Recap** shows your plays, top songs and artists, and listening streaks for **Last 7 days**, **Last 30 days**, **This year**, **All time** or **Past years**. Its story card shows the first song you played in the period and your biggest month. Listening time is estimated from song lengths.

### Import listening history

Open **For you → Recap → Bring in your history → Import history** and choose one or more files. Allstarr reads exports from Spotify (request **Extended streaming history** in Spotify's privacy settings, or import the basic **Account data** export), YouTube Music (a Google Takeout of **YouTube and YouTube Music** history in JSON), Apple (request a copy of your Apple Media Services information and import the ZIP), Last.fm, ListenBrainz, Maloja and Koito. Spotify's basic export dates plays to the minute and Takeout keeps no song lengths, so a play from those files within 90 seconds (Spotify) or 4 minutes (YouTube Music) of the same song already in your history counts once. Files can be up to 500 MB unless your administrator set a lower limit.

Review each file's preview before you confirm it. Imports run in the background and never scrobble, download music or create hearts. Imported plays appear in Recap at their original dates. **Use imported history** in **Your taste** decides whether they shape your long-term taste; it is on by default. Deleting an import removes its plays.

### History

**History** lists every play in your history, newest first: songs played through Allstarr, imported history and plays sent by your listening apps. **Not matched** marks a play Allstarr hasn't tied to a song yet. Open a play to correct its title, artist, album or the time it was played; a corrected song is matched again, and Recap, taste and mixes follow. **Remove play** takes a play out of your history after you confirm; scrobbles already sent to Last.fm or ListenBrainz stay there.

**Listening apps** lets other players and scrobblers add their plays. **Create token** makes a personal token, shown once with **Copy**; turn on **Send to connected services** first if plays sent with it should also be scrobbled to your Last.fm or ListenBrainz. In the app, choose ListenBrainz and enter the **Address for apps** (your music-client address followed by `/allstarr/listenbrainz`) as its server and the token as its ListenBrainz token. A song Allstarr already heard within ten minutes counts once. **Revoke** stops a token; plays it already sent stay.

## Lyrics

Music apps get lyrics from the sources your administrator set in **Settings → Music sources → Lyrics**, tried in that order. The order can include lyrics saved next to kept copies and your media server's own lyrics.

To fix a song's lyrics, open it in **Matches** and choose **Wrong lyrics?**. Preview each source, then choose **Use this source for this recording**. This saves a source, not the words; if the source goes away, Allstarr goes back to the normal order. Administrators can save the choice for **Only me** or the **Household**. **Use household default** or **Use automatic selection** removes a saved choice.

Sources, their order and how each one works are in [lyrics sources](operations/lyrics.md).

## Favorites and kept songs

Hearting a service song in your app saves it to your favorites. By default Allstarr also saves a permanent copy (a kept copy) using an account you can use, so the song keeps playing even if that account is later disconnected. A song already in your library is not downloaded again, and a copy someone else in the household already kept is reused.

Your saved service songs show in your app's favorites views (Jellyfin favorites, Subsonic starred lists), next to your library favorites. Removing the heart cancels pending work and releases your hold on the copy. When nothing holds a kept copy any more, it is deleted after a 24-hour grace period. Hearting it again in that time keeps it.

With the default setting, hearting never puts music in your media-server library, retags files or sends a love to Last.fm. To add a song to the library, use [To library](#to-library).

Kept copies, library additions and playlist keeps take turns on each service account, so a large keep does not get the account flagged: by default Qobuz and Deezer start a download at most every 30 seconds and 400 a day, Apple Music every 60 seconds and 200 a day, and extensions are not paced. A song waiting its turn shows when it starts, and waiting songs keep their place through restarts. Administrators change the gap between starts and the daily limit for each service in **Settings → Library → Download pacing**, where 0 switches either off and **Use default** goes back to the default; the card also shows each account's last and next start, how many downloads wait and how many started today. Playback is never paced. When a service has an outage, downloads wait for it instead of failing, and a song is never marked as unavailable because its service could not be asked.

If a paid account drops to a free tier or a lower plan (it starts sending previews, or lossy files where lossless was set), Allstarr stops downloading from it rather than saving worse files, and says why on the affected keeps and additions. Downloads resume by themselves once the account is signed in again, or when an administrator chooses **Resume** on the account in **Settings → Library → Download pacing**. Allstarr also refuses a lossless file that is mostly silence for its length, the shape of a preview or a cut file padded out.

## Scrobbling

Connect Last.fm, ListenBrainz, multi-scrobbler or Koito in **Sources → My accounts**. Each listener connects their own. Songs streamed through Allstarr are always scrobbled; songs from your own library are scrobbled only if your administrator turned that on.

Listens that couldn't be sent show at the top of **My accounts**. **Retry all** sends them again; **Reconnect saved account** fixes an expired sign-in first. If a listen may already have arrived, check the service's history and choose **Already in history** or **Retry**. **Confirm destination** picks the account for older listens. Queued listens never move to a different account on their own.

Delivery and repair are in [scrobble delivery and recovery](operations/scrobbling.md).

## Activity

**Activity** shows what Allstarr has been doing for you.

- **History** lists finished work by song or playlist, with its source and result. Routine upkeep shows only when it fails. Open an entry for its details and next step.
- **Plays** lists what you played, where it played from and how long it took to start. Filter by **Played**, **Stopped**, **Problems** or **Slow starts**. Open a play for **Wrong song?**, **Look for it again**, **Report a problem** or **Copy diagnostics**.

Administrators also see **Jobs** (running, waiting, failed and finished work, with **Cancel job…**), **Tasks** (playlist schedules, health checks and backups, with **Run now**) and **Reports**. **Mine** and **Everyone** switch between your work and the household's.

A task that couldn't start says why. **Skipped** means its service account or listener is turned off, or the account can't be used for it; the task runs again on its normal schedule once that changes. **Needs attention** means the run failed to start; the task tries again after a wait that grows each time, up to six hours. Other tasks keep running either way.

## Listening settings

<a id="listening-preferences"></a>

Open your name in the sidebar, or **More → Listening settings** on a phone. These choices are yours and work in both Jellyfin and Subsonic apps. Changes save as you make them.

- **Explicit songs:** **All**, **Hide clean/edited versions** (keeps naturally clean, explicit and unrated songs) or **Clean only** (also hides songs whose rating isn't known). An administrator can lock you to Clean only.
- **Mark external songs** shows **[A]**; **Mark explicit songs** shows **[E]**. Both are on by default.
- **Playback start:** **Fast start** prefers the quickest lossless source, **Balanced** (the default) favors quality when songs still start within about three seconds, **Best quality** always prefers the highest quality. Between services of the same quality, the one that has been starting soonest goes first; your household's service order decides when none has been timed yet.
- **Quality limit** can be lower than the household's limit, not higher. It applies to everything you play, your own library included.
- **Your music libraries**, shown when there are several, picks the libraries your mixes, autoplay and search draw from, in every app. A streaming song whose only copy in your library sits in a library you left out shows as the streaming song.
- **Reset to household defaults** drops your choices.

Reload search results, playlists or queues in your app to see changes.

Other settings for you are under **Settings**: **Appearance** (theme on this device), **Adding to the library** (your own file naming, quality and tags for library copies) and **Alerts** (where Allstarr tells you when your own accounts need attention, and the good news you choose, by ntfy, Discord, Telegram, Gotify or webhook).

## Report a problem

Use **Report a problem** in the sidebar, on Home's now-playing card, in a playlist song's details, in Matches, or on a play in Activity. Choose what went wrong (**Won't play**, **Can't seek**, **Wrong song**, **Wrong lyrics**, **Wrong details** or **Something else**) and add a short note with the app and what you tried. Leave out passwords, tokens and private links.

A report started from a song includes its details, such as the saved match and where it played from. Reports stay inside Allstarr for your administrator. Reporting doesn't change a match or lyrics by itself.

## For administrators

### First setup

1. Start the stack as the [quick start](../README.md#quick-start) shows and open the dashboard.
2. Under **Connect your media server**, choose **Jellyfin** or **Subsonic**, enter its address and sign in as a media-server administrator. Use an address that works from inside the container, such as `http://host.docker.internal:8096` for Jellyfin on the same host. Media servers Allstarr can reach are offered as choices that fill in the type and address. On Jellyfin, leave **Let Allstarr tell Jellyfin when it adds songs** on (the default) so Allstarr can index your library and keep playlists in sync. The password is discarded. The connection is saved in the data folder and Allstarr restarts. If setup can't reach the server, see [troubleshooting](operations/troubleshooting.md#setup-cant-reach-the-media-server).
3. Sign in and work through **Set up Allstarr**. Mark each step **Reviewed, continue** or **Skip for now**; progress is saved for your account. **Finish setup** skips the remaining optional steps. Reopen it any time from **Settings → Backups and health → Walk through setup again**, or **Continue setup** on Home. Nothing is reset.
4. Connect services in **Sources** and set their order in **Settings → Music sources**. Without a streaming account of your own, the guide's **Choose your sources** step asks whether to use the SpotiFLAC extension catalog (now published as [Mornye](https://github.com/mornyeapp/Mornye-Extension)): **Yes, add this catalog**, then install the services you want from it. Other people make these extensions, not Allstarr, and each one shows what it may do before it is turned on. Some, such as Deezer and Tidal, sign in through a check page; Allstarr's sign-in helper does that by itself, and only if it can't does their page under **Sources** show how to finish it by hand.
5. Set the address listeners use in **Settings → Apps → Music-client address**, so each listener's settings can show it.
6. Test ordinary library playback in a music app before adding playlists or services.

Upgrading from version 2: keep your Compose file and `.env`, and start the new image. On a Jellyfin server, version 3 imports your old settings by itself on its first start and restarts once, so your music apps keep working. After you sign in, the setup guide's **Review previous settings** step shows what was imported and which accounts need you; on a Subsonic server you preview and import your old settings there. See [upgrade from version 2](operations/deployment-profiles.md#upgrade-from-version-2) and [legacy `.env` import](operations/legacy-env-import.md).

### Sources

<a id="integrations"></a>

**Sources** has two tabs.

- **Services** lists every service Allstarr can use: built-in ones, public ones and installed extensions. Filter by **Needs attention**, **In use**, **Off** or **All**. **Add extension** installs an extension from a catalog, or from a download link with its SHA-256 checksum, and lets you review its access before you enable it.
- **Accounts** lists every saved account. Listens that couldn't be scrobbled show at the top, and **Shared provider hearts** sits below the list.

A service is something Allstarr can talk to. An account is a saved sign-in for a service, with who may use it. Extensions add services.

Open a service to see:

- **Use this source**: **Everyone** sets the household default; each listener can override it under **Just you**.
- **Last 30 checks**, and under **Automatic routing**, any pause after repeated failures with **Resume now**. Other sources keep playing during a pause.
- **Settings, accounts and tests**: **Connect account**, **Test connection**, **Measure start time** and any **Server settings**.

Opening a page never runs a check; **Check now** does.

To connect a service:

1. Open it in **Sources → Services**.
2. Choose **Connect account**, or fill its **Server settings** if it has some.
3. Pick the smallest audience that needs it: **Personal** for one listener, or **Shared** for everyone.
4. Save, then test it.

Saved passwords and keys are never shown again. Leaving a secret field blank while editing keeps the saved one.

A listener's own Personal account is used before a Shared one. Listeners manage their own Personal accounts; administrators manage Shared accounts and can assign a Personal account to a listener. Listeners can connect their own accounts unless you turn off **Listeners can connect their own accounts** in **Settings → Music sources**.

**Edit access** changes an account's audience. Sharing an account lets everyone use it, and its service limits. Making it Personal again stops new use but can't take back audio already played. More in [configuration](operations/configuration.md).

Some services have their own setup:

- **Apple Music** has a three-step checklist: connect the Apple Music account, sign in for playback with the same Apple account, then **Test playback**. See [Apple setup](operations/apple-download-provider.md).
- **SpicyLyrics** needs a free key: choose **Get a free API key**, then **Connect account**.
- **Tidal** uses each listener's own subscription. In **Connect account**, choose **Sign in with Tidal** and sign in to Tidal in the tab it opens. Tidal then opens an address starting with `https://tidal.com/login/auth?code=`; if that page moves on, copy it from the browser's history. Paste it into **Tidal sign-in** within ten minutes and save. A Tidal refresh token from another tool works too; fill **Client ID** only if that token was issued to a different Tidal client. Playback uses the best quality the subscription allows: CD-quality FLAC seeks like any file, while hi-res FLAC starts at once and seeks once it is cached.
- Extensions that need a verified sign-in show a **Sign in** step on their account. See the [extension SDK](extensions/sdk-v1.md).

**Shared provider hearts** links a Jellyfin profile and a Subsonic profile that belong to the same person, so hearts on service songs apply to both. Both must have signed in before. Review the names and profile codes before you confirm; matching names alone don't prove it's the same person. The first link combines existing hearts and can't be undone here. Everything else stays separate.

### Concerts

Allstarr can list upcoming concerts of the artists you follow: the dates near you, and each artist's other dates. The dates come from Ticketmaster, and every date links to Ticketmaster's own page for tickets. Allstarr sells and reserves nothing.

Concerts are off until an administrator saves a Ticketmaster key:

1. Create a free account at [developer.ticketmaster.com](https://developer.ticketmaster.com/) and open **My Apps**. The app made for you there has a **Consumer Key**: that is the API key. A free key allows 5,000 requests a day.
2. Save the key and where "near" is: a two-letter country code, and either a city or a latitude and longitude with a radius in kilometres. With only a country, the whole country counts as near.

The dashboard has no page for concerts yet. Until it does, an administrator saves both with `PUT /api/admin/concerts/settings` on the dashboard address while signed in, with a body such as `{"apiKey":"…","countryCode":"DE","city":"Berlin","revision":""}`; `GET` on the same address returns `revision` for the next change and whether a key is saved. The key is stored encrypted and never shown again. Music apps read concerts through the [client API](api/v1.md#concerts), where each listener can also set a place of their own.

What to expect:

- Ticketmaster is asked only when someone opens a page that shows concerts. An artist's dates are then kept for 12 hours, so a first visit can take a few seconds per ten artists and later visits are immediate. Nothing is checked in the background.
- When the day's requests are used up, concerts pause until Ticketmaster's reset time and the dates already known stay visible.
- An artist is found by exact name. An artist Ticketmaster doesn't list under that name shows no dates, and a tribute act or a sports team with a similar name is never shown in its place.
- Ticketmaster receives the names of the artists you follow and, for artists with very many dates, the place you saved. It receives nothing about who is listening.

### Settings

Settings saves as you change it. Settings marked **Restarts Allstarr** restart it when saved. **Find a setting** at the top searches every setting. Each page says whether it affects **Just you** or **Everyone**.

**Sound quality**

- **Audio quality** is the household ceiling for what services send. Songs in your own library play and download as they are; a music app's own quality setting is always followed. **What each source sends** shows what each service is asked for and what it actually delivered.
- **Playback start for everyone** is the default listeners start from.
- **Prefer your own music when unsure** favors your library among matches that aren't certain. It never raises a match's confidence.

**Music sources**

- Tabs **Search**, **Downloads**, **Streaming**, **Playlists** and **Lyrics** each hold a source order. Drag to reorder; **Sort by score** orders sources by their measured score. Your library always plays first when it has the song.
- **Lyrics**: **Translate lyrics for apps** and an optional LibreTranslate address. **Save a chosen lyrics version to the song's file** writes an administrator's pick for a library song into the file's lyrics tags, for everyone; it is off by default. See [lyrics sources](operations/lyrics.md#saving-a-chosen-version-to-the-songs-file).
- **Listeners can connect their own accounts** is on by default. Turning it off stops new listener accounts; existing ones keep working.

**Library**

- **Libraries to use** picks which media-server libraries Allstarr reads. Changes apply without a restart.
- [Adding to your library](#adding-to-your-library) settings sit here too.
- **Downloads**: **Just the song** or **Whole album**.
- **Imported playlists** and **Folders** hold playlist matching and download paths.

**Apps**

- **Client API for apps** lets signed-in apps use Allstarr's extra features, such as song details, synced lyrics and mixes. It is off by default. See the [client API](api/README.md).
- **Music-client address** is the address listeners use in their apps. **Connect a music app**, below it and in each listener's settings, shows it with their username.
- **Browser apps** lists browser origins allowed to call Allstarr.

**Mixes and discovery**

- **AudioMuse** connects sound analysis. Choose **Edit connection** and enter its address and API key. Mood mixes and **Your sound** in Your taste use it. Sound-based Instant Mix and the OpenSubsonic sonic-similarity calls also need the `development` release profile.
- **Let listeners add mixes to their apps** is on by default. It covers mixes only; each smart playlist has its own **Show in my apps** switch.
- Similar-song fallbacks from Last.fm, ListenBrainz and Deezer, used in that order when a service has no suggestions. They also supply the tag charts behind mood and daily mixes. ListenBrainz and Deezer need no account. **How each source answered last** shows whether each one is working, resting after too many requests, refusing or needs an account; it starts fresh when Allstarr restarts.

**History and scrobbling**

- **Scrobble songs from your own library** is off by default. Leave it off if your media server already scrobbles them, so each play counts once.
- **Activity history** sets how long Activity keeps records.

**People and sign-in**

- **Listeners** lists everyone with their recent plays. Open a listener to turn on **Clean only, locked**, or, when trusted listeners may add songs, **Adds to the library without approval**. **See their activity** opens their plays.
- **Explicit songs for everyone** sets the household filter.
- **Media-server access** (Jellyfin) keeps playlist sync and library scans working when no one is signed in. **Change access**, then **Verify access** with a Jellyfin administrator sign-in; this restarts Allstarr. On Subsonic, each listener grants access themselves.
- **Playlist editing** shows how many listeners allowed it, and a **Household fallback** sign-in for those who haven't.
- **Single sign-on** connects an OpenID Connect provider. **Save and restart** applies it. See [OIDC login](operations/webui-access.md).
- **Network** shows which networks can reach the dashboard. These are set in Compose or `.env`.

**Alerts**

**Open problems** lists what needs attention now. **Household alerts** sends problems and chosen good news to ntfy, Discord, Telegram, Gotify or a webhook; listeners add their own channels for their accounts and their own news. A channel's **Events** button picks which problems and good news it sends and sets its quiet hours; it can also send an example of any good-news event. **Recent deliveries** lists what was sent, how many pieces of news each message gathered and when held news goes out. **Messages** changes the wording of each good-news event, with a preview, and the batching window that gathers news into one message. **Low disk space** sets the warning and critical limits. Use **Send test** in a channel's menu to check it, and **Send again** on a failed delivery after fixing its channel. [Alerts and notifications](operations/notifications.md) has the details.

**Storage and speed**

- **Song cache**: **Cache played songs** (on by default), **Maximum audio cache (GiB)** (2 GiB by default) and **Keep cached songs for (hours)** (72 by default).
- **Speed**: **Provider streams per listener** (6 by default), **Concurrent media conversions** (2 by default) and **Search wait for music services (ms)**.
- **Advanced: cache times, file checks and cleanup** holds cache times, **Saved-file verification** and cache cleanup.

These limits apply to new work without a restart. When a limit is reached, new service requests get a busy answer instead of waiting forever; music from your library is not affected. See [audio capacity and cleanup](operations/storage.md).

After copying a stopped installation's whole data folder, **Saved-file verification** shows progress checking the kept and downloaded files, and lets you retry. Follow it in **Activity → Everyone → Jobs**. Changed or missing files stay unavailable; verification never replaces their contents.

**Backups and health**

See [Backups and health](#backups-and-health).

**Advanced**

- **Look up songs on your other services** asks link services such as song.link where else a song lives, so playback and lyrics can use your other services. It is off by default. Optional **MusicLink API key** and **song.link API key** sit with it.
- **Install extensions from outside your home network** is off by default.
- **Challenge solver URL** points to your own FlareSolverr or Byparr service, for example `http://flaresolverr:8191`, for sources behind Cloudflare checks. **Test** checks it. **Solver timeout** defaults to 60 seconds.
- **Music server** shows the media-server type. It is set by the deployment.

The full list of what lives where, and what can still be set from Docker, is in [configuration](operations/configuration.md).

### Adding to your library

Allstarr needs write access to the music folder Jellyfin reads. Set it up in **Settings → Library → Where added songs go**. **Available** means a folder can be chosen; it does not mean new songs go there. When there are several, choose **Add songs here** on the one you want. The chosen folder shows **Adds go here**. With only one accessible folder and no choice saved, Allstarr uses it.

If the container can't reach the folder, mount it once, for example `- /path/to/music:/music` in Compose. The host path must be the music folder on the machine running Allstarr; if Jellyfin runs elsewhere, make that folder reachable from the Allstarr host first. Choose **Set path**, enter the **Path inside Allstarr** (for example `/music`), then **Use this folder**. Allstarr checks it can write there with a temporary file and removes it.

`Promotion__AllowedBase` is optional. When set, approved folders must sit below that absolute directory inside the container. Paths that climb out of it and symbolic links are rejected. Allstarr writes songs only inside approved folders.

The rest of the page is a profile: the **Household default**, which listeners follow, or **Your profile**.

- **Default unit**: **Just the song** (the default) or **Whole album**. **Remove kept copy** releases the kept copy once Jellyfin has the song; it is on unless you turn it off.
- **Who adds without approval**: **Admins and trusted listeners**, or **Admins**. Everyone else sends a request, which appears in **To library** for you to **Approve and add** or **Decline…**.
- **Each listener's allowance** (household default only): **Limit what listeners add** caps how much one listener may add in a rolling **Window**, by **Additions** (an album counts as one), by **Storage**, or both. Additions past it wait and start by themselves when room frees up. Administrators have no allowance.
- **How added files are named**: **Autodetect** reads the chosen folder and resets the pattern to what it finds, but only when at least five songs are sampled and all of them match. Otherwise your pattern stays and you choose one yourself. Review the examples, then **Use this naming pattern**. Changing the folder or pattern needs this confirmation again.
- **Quality of added songs** and **Tags and extras** set the lowest quality to add, the hi-res ceiling, lossy fallback, MusicBrainz tags, cover art, synced lyrics and ReplayGain.

With **MusicBrainz tags** on, Allstarr finds the song's release on MusicBrainz by its ISRC, or by its title, artist and length when the service gives no ISRC or MusicBrainz does not know it, and tags the file from it, the way a music tagger does: the MusicBrainz ids, sort names, label, barcode, release country, status and type, original date, and the album's name as MusicBrainz writes it (a service's "- EP" or "- Single" is dropped). The release must agree with the service's album on name, track number and track count. When none does, the service's own tags are used. When MusicBrainz doesn't answer at all, the add waits at its tagging step and asks again every few minutes; after about ten minutes it uses the service's own tags.

An added file gets the song's real cover or none; a service's logo is never written as one. **Embedded cover size** sets how large the copy inside the file may be: 1,000 pixels a side unless you change it, or **Full size** to keep the service's own. `cover.jpg`, when you ask for one, is always full size.

Lyrics inside a song file go in twice. The tag every player and media server reads as lyrics holds them line by line, the form all of them understand. Word-by-word timing goes in a tag of its own (`WORDLYRICS`), which Allstarr reads back from the file for its own apps, and in the `.lrc` file when you ask for one. Word times are kept out of the usual tag because a media server that meets them there serves the lines mangled (Jellyfin drops the spaces between words). Once Jellyfin shows the new song, Allstarr hands it the word-by-word version directly, so apps connected straight to Jellyfin can show it too. Nothing extra is written to your music folder; a full metadata refresh of the song in Jellyfin goes back to the line-by-line lyrics from the file.

An album goes into your music folder whole. Songs that are ready wait until the rest are, then all of them are placed together, so Jellyfin never shows half an album. If some songs can't be added after their tries, the others are placed and the addition names the songs still missing; the wanted list (**Library → Wanted**) tries those again.

A song you deleted from your media server can be added again. The new file takes over the plays and matches of the one that is gone, and each listener's heart on the deleted copy is set again on the new one. The same happens when Jellyfin gives a moved, renamed or rescanned song a new id: hearts, play counts and last plays follow it within an index pass, but only when exactly one song still there is the same recording. Nobody gets a heart they didn't give. On Subsonic servers only hearts follow, for listeners who saved their sign-in for playlists. Until then, a song deleted from Jellyfin stops counting as in your library within about a quarter of an hour, or at once when it fails to play, and plays from your services where they have it.

Before adding, Allstarr checks the destination again:

- If a matching album folder already has a different year, choose the existing year or the source's year. Only the folder name changes; the tags don't.
- If the existing album's layout doesn't fit the chosen pattern, adding stops until you choose a pattern that fits.
- A song missing a year or track number that the pattern uses can't be added. Allstarr first fetches the release's details; if they're still missing, pick a release with complete details or a pattern without those fields. It never drops the year or uses track `00` silently.

Kept songs stay playable and downloadable while adding to the library isn't set up. Existing kept copies keep their file names; naming changes apply to new copies. Ownership and safety rules are in [adding songs to the backend library](operations/storage.md).

### Cached and kept songs

- **Cached** songs are temporary copies of songs played from services. They are kept for 72 hours after their last play by default, and the size limit can remove them sooner. Allstarr can fetch them again. A song appears in Cached once its download finishes, even if you skipped it.
- **Kept** songs are permanent copies: from hearts, from playlists with **Keep downloaded copies**, or because someone chose **Keep**. Cache cleanup never removes them.

In **Library → Cached**, choose **Keep** on a song to move it to Kept without downloading again. **Cache settings** opens **Settings → Storage and speed**.

In **Library → Kept**, **Add to library** starts an addition; choose **Only this song** or **Add album to library**. **Stop keeping** removes only your own Keep. Hearts, playlists and other listeners' Keeps still protect the file; when the last one goes, the 24-hour grace period starts. **Delete kept copy…** removes it for everyone.

Neither folder is in the database backup. Back up kept and downloaded music yourself; see [storage operations](operations/storage.md).

### Duplicate songs

**Library → Duplicates** lists songs your media-server library holds more than once. Each song shows why its copies count as one song: **Same ISRC** (the recording code in the tags), **Same MusicBrainz recording**, **Identical audio**, or **Same title, artist and length** (within two seconds). Live takes, remixes and edits, other parts, other discs or tracks of the same album, and one file listed twice are never duplicates. The totals say how many copies Allstarr can move aside and how many are left for you; **Can move aside**, **Left for you** and **Held copies** narrow the list.

Open a song to see every copy, the kept one first, with its file, format, length, album, whether Allstarr added it and how often playlists use it. Each copy has a plan and the reason for it:

- **Keep**: the copy a playlist uses, then one someone picked for a match, then the best format, then the album copy over a single.
- **Move aside**: a copy Allstarr added itself. It can go to the holding folder.
- **Leave for you**: a file that was already in your library. Allstarr never changes those; the reason names the file to delete or move yourself before rescanning the library.

**Move … aside…** checks the song again and shows, in the panel, exactly which files move and where: into `.allstarr-quarantine`, a hidden folder at the top of the library folder Allstarr adds songs to, with each file's lyrics file. Media servers don't look there, so the copy leaves your library at the next scan. Playlists, matches, plays and hearts that used it switch to the kept copy. Nothing is deleted. If the song changed since the list was made, nothing moves and the panel says so.

**Held copies** lists what was moved aside and when. **Restore** puts a copy back where it was; playlists, plays and hearts stay with the kept copy. Restoring is refused when another file has taken its place. Delete held copies from the holding folder yourself once you no longer want them. The rules behind the list are in [duplicate songs](operations/storage.md#duplicate-songs).

### Better copies

**Library → Better copies** lists songs in your library that a service you use has in better quality: a lossless copy of a song you have as MP3 or AAC, or a higher bit depth or sample rate of the same recording. Allstarr looks once a week (administrators can choose **Check now**) and only offers a copy of the same recording at the same length; a live take, remix or edit is never offered for a studio song.

Nothing changes until you approve it. Open a song to compare the two copies and see why they're the same recording, then choose **Replace with better copy…**: the panel says exactly what happens before you confirm. Allstarr downloads the copy, checks that it plays all the way through, has the same length and isn't a lower quality converted up, copies your tags and cover onto it, and puts it where the current file was. The current file goes to the holding folder (see [Duplicate songs](#duplicate-songs)); nothing is deleted, and **Restore original** puts it back. Playlists, plays and hearts move with the song. If any check fails, the library is left as it was and the song says why.

Only the person who added a song decides on it; an administrator decides for songs that were already in the media server's library. Files Allstarr didn't place itself are listed as **Replace by hand**, with the file to swap. **Keep current file** dismisses a copy; it comes back only if an even higher quality turns up.

### Backups and health

**Backups.** **Settings → Backups and health** shows the last verified backup, its size and the next run. Daily backups are on by default at **03:00 UTC**, keeping 14 daily, 8 weekly and 10 manual copies. Change **Backup time (UTC)**, **Daily copies**, **Weekly copies**, the **Backup folder** and **Manual copies** in **Backup schedule**. **Back up now** makes a snapshot in the background; wait for it to finish before you **Download** it. A saved backup's **More** menu has **Restore…** and **Remove…**; removing deletes that backup's file from the backup folder.

A backup holds the database and encryption keys, including the keys that protect extension sign-ins, so keep downloaded ZIP files private. Audio, kept songs, the track cache and installed extensions are not included; back them up separately. A different backup folder must already exist inside the container; mount synchronized storage first.

To restore, choose **Restore…** on a saved backup or **Restore from a file**, then type `RESTORE`. **Back up the current state first** is offered. The restore takes effect when Allstarr next restarts; it doesn't restart on its own. Details are in [storage operations](operations/storage.md).

**Health checks.** Scheduled checks are off until you turn on **Enable scheduled checks**. They run every 30 minutes by default; **Run now** works with scheduling off.

- On Jellyfin, checks use the server API key saved during setup and are read-only: server connection, library search, song details, an audio sample, seeking, artwork and lyrics. They don't create sessions, favorites or playlists.
- On Subsonic, checks need a dedicated non-administrator **Health listener**. Saving marks that listener as a test listener for good: its plays are left out of history, mixes and scrobbles.

An optional **Webhook URL** gets an alert when the same step fails twice in a row, and a message when it passes again. App sign-in and service checks are separate: service checks are in **Sources**.

**Support bundle** gathers the version, settings, health, recent errors and the last log lines for a bug report, with secrets, addresses and ids removed. Open any part to read exactly what it holds, then **Download zip** to attach it.

Under **Advanced: media and playlist tests, request logging**, **Test media pipeline** and **Test playlist readiness** run one-off checks.

### Problem reports

**Activity → Reports** collects listeners' reports. Filter **New**, **Seen**, **Fixed** or **All**. Opening a report doesn't change its status; pick a **Status** and **Save status**, or **Mark fixed**. **Review match** and **Review lyrics** open the song's match or lyrics when the report has them. Saving a match from a new report marks it **Seen**.

## Safety and recovery

- Keep the dashboard on a trusted network or behind an authenticated proxy. See [dashboard access](operations/webui-access.md).
- Use a separate service account where a service allows it, and share accounts with the smallest audience.
- Review previews before imports, restores and bulk removals.
- Make and download a verified backup in **Settings → Backups and health** before an update.
- Back up your configuration, kept music, extension packages and optional service sign-ins separately; see [storage operations](operations/storage.md).

For exact procedures, see [configuration](operations/configuration.md), [storage operations](operations/storage.md) and [client compatibility](operations/client-compatibility.md).
