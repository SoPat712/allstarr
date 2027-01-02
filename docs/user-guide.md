# User guide

Allstarr comes in two parts:

- **Music apps** connect to the Jellyfin or Subsonic port, normally `5274`. That's where you listen.
- **The dashboard** runs on port `5275`. It's where you connect services, import playlists, review matches, find mixes and change settings. It isn't a music player.

The first half of this guide is for everyone. The second half, [For administrators](#for-administrators), covers sources, settings, adding songs to the library, backups and health.

## Sign in

Open the dashboard and sign in with the same username and password you use for your media server.

- **Keep me signed in** keeps you signed in on that browser for longer. The session lengths are in [dashboard access](operations/webui-access.md).
- If your administrator set up single sign-on, choose **Continue with** and then your provider's name. The first time, you enter your media-server password once to link the two. If the sign-in page only shows that button, your administrator allowed only single sign-on. See [OIDC login](operations/webui-access.md). Your link and **Disconnect…** are in **Settings → Listening** (administrators: **Settings → People and sign-in**).
- On a Subsonic server, **Allow Subsonic access** lets Allstarr keep your password (encrypted) so it can read your library in the background and update your playlists. It starts unchecked, and you won't see it if you allowed it a moment ago in the setup's Connect form. You can always turn it on later; see [Allow playlist editing](#allow-playlist-editing).

## Find your way around

The sidebar has **Home**, **Library**, **For you**, **Sources**, **Activity**, **Settings** and **Report a problem**. Your name in the sidebar opens your **Listening settings**. On a phone, Home, Library, For you and Activity sit along the bottom, and **More** holds Listening settings, Sources, Report a problem and (for administrators) Settings.

![Home on a desktop: two songs playing now, one from the library and one from Qobuz, above cards for Library, Matches, Sources, Storage, Background work and Backups](images/guide-home.webp)

<img src="images/guide-phone-home.webp" width="260" alt="Home on a phone: the songs playing now, this week's listening and recent activity, with Home, Library, For you, Activity and More along the bottom">

What you see depends on whether you're a listener or an administrator:

| Page | Listeners | Administrators also get |
| --- | --- | --- |
| Library | Playlists, Smart playlists, Matches, To library, Wanted, Move your music | Cached, Kept, Duplicates, Damaged, Replace songs, Lyrics and covers, artist matches in Matches, and any listener's wanted songs |
| Sources | **Available services** and **My accounts** | Every account, shared accounts, extensions and checks |
| Activity | Events and Plays | Jobs, Tasks, Reports, and an **Everyone** view of household work |
| Settings | Listening, Appearance, Adding to the library, Alerts | Every household and server setting |

Pages update on their own when something changes, even when the change was made in another tab. Anything you've typed into a form and haven't saved yet is kept.

### Your first visit

The first time a listener signs in, Home has a **Get started** card with a few steps:

- **Connect a music app** shows the server address and your username right there, each with **Copy**. It's done once you play a song in an app through Allstarr.
- **Connect your own account** opens **Sources → My accounts**. You only see it if your household lets listeners connect accounts and has a service on that takes one.
- **Bring a playlist** opens **Library → Playlists**.
- **Pick a few artists** gives your first mixes somewhere to start.

Do them in any order. Each one ticks itself, also when you did it somewhere else. **Skip for now** puts a step aside, and **Undo** brings it back. **Hide these steps** puts the whole card away, and once every step is done or skipped it's gone for good. That's remembered for your account, so it's the same in every browser. Everything in it stays in **Listening settings**, **Sources** and **Library**.

If you've been listening through Allstarr for a while, you won't see the card. Administrators have the [setup guide](#first-setup) instead.

## Connect your music app

Your settings show everything a music app asks for. Open **Listening settings** (your name in the sidebar; on a phone, **More → Listening settings**) and find **Connect a music app** at the bottom. Administrators also find the same card in **Settings → Apps**. It shows the server address your administrator set, plus your username. Use **Copy** next to each one, then sign in to your app with your usual media-server password. If the address is empty, ask your administrator for it; typing one in there only changes what you copy.

[Connect a music app](operations/connect-apps.md) has the steps for Feishin, Finer Player, Musiver, Finamp, Tempo and Symfonium, says how far each one has been checked, and suggests what to try on your first listen. App-specific limits are in [client compatibility](operations/client-compatibility.md).

## Search and play

Your music apps show your own library just like before. Songs from connected services show up in search, in playlists you import, in mixes and in your favorites. They don't show up when you browse your media-server library.

- Songs from outside your library are marked **[A]**, and explicit songs **[E]**. You can turn either marker off in [Listening settings](#listening-settings).
- Paste a Spotify, Apple Music, Deezer, Qobuz, Tidal or YouTube Music link to a song, album or artist into search in any app, and you'll find exactly that. If it's a song from a service your household doesn't use, Allstarr finds it on one it does, by its ISRC or by its title, artist and length.
- When a song is in your library, it plays from there. Otherwise Allstarr plays it from a connected service. If the first source is slow to start, Allstarr also tries the next one and keeps whichever starts first.
- Each service has a **Use this source** switch on its page in **Sources**: **On** (used automatically), **Manual only** (shown in search and matching for you to pick, but never used on its own; if it can't play the song you picked, the same recording from another source plays), or **Off**. **Follow** uses the household setting. The regular background check skips a service that is **Manual only** or **Off** for the household and every listener; **Test** on its page still checks it.
- Services can rate-limit requests or ask for verification. When a source is slow or refuses, Allstarr tries your other sources that have the song on its own, a few at a time, and plays the first that answers. If none can, your app is told when to try again; try again in a few minutes or pick another source. If it keeps failing, please [report it](#report-a-problem) with the song and your app version.

A few built-in sources need no account at all:

- **Monochrome** is a lossless streaming source that needs no account. It plays songs other sources have found, but it can't search on its own. Since December 2026 the service asks for a check in a web browser before it plays anything. The session helper that comes with Allstarr (the same one that signs Mornye extensions in) passes that check for you, and the playback session it gets lasts about 12 hours, so Allstarr renews it before it runs out. If the helper is off or can't pass the check, Monochrome's page in **Sources** says **Needs a browser check** and your other sources play those songs instead. Pressing **Test** on that page asks the helper to try again (at most every few minutes, so it doesn't open a browser over and over).
- **ArtistGrid** lists individual versions from artist trackers, such as leaks and alternate takes. It's **Manual only** by default. Search for the artist's name (and a song title, if you like), then pick the exact version in a match. A title alone finds nothing, because ArtistGrid lists songs by artist. To change that, open ArtistGrid under **Sources** and choose **Build the title index**: Allstarr then fetches every list once, slowly (about twenty minutes), and keeps its own copy to search by title; it takes around 10 MB. Nothing is fetched until you start it, and you can refresh or remove the copy there.

If you're curious how playback picks a source, or what `[A]` titles mean in each app, it's all in [client compatibility](operations/client-compatibility.md).

## Library

**Library** has Playlists, Smart playlists, Matches, To library, Wanted and Move your music. Administrators also see Cached, Kept, Duplicates, Damaged, Replace songs, and Lyrics and covers; see [Cached and kept songs](#cached-and-kept-songs), [Duplicate songs](#duplicate-songs), [Damaged files](#damaged-files), [Replacing a song](#replacing-a-song) and [Songs without lyrics, albums without a cover](#songs-without-lyrics-albums-without-a-cover).

### Playlists

Choose **Import playlist** to bring a playlist into your apps. Nothing changes on the service itself.

1. **Choose.** Under **Paste a link**, paste a public playlist link, such as a Spotify or ListenBrainz playlist; no account needed. Under **From my accounts**, pick playlists or **Liked Songs** from your connected accounts. **Other playlist sources** has a few more options: a public playlist by link, **Browse a Spotify user** to pick one of a public profile's playlists, and Last.fm **Loved tracks**, **Top tracks** or **Similar tracks** from your own Last.fm account. Under **Charts**, you can follow a public chart without an account: Deezer's overall and genre charts, its chart playlists per country (such as Top Worldwide or Top France), and Apple Music's most-played songs per storefront. Filter by **All**, **Deezer** or **Apple Music**, or search by name. A chart starts on **Keep in sync**; once you follow it, it's a feed and updates on its schedule like any synced playlist.
2. **Options and review.**
   - **Import once** takes a snapshot and ignores any later changes. **Keep in sync** checks for changes on the schedule you pick: **Every hour**, **Daily at 3:00 AM** or **Mondays at 3:00 AM**. Anything more often than once an hour needs an administrator.
   - **New playlist** creates a playlist in your apps named after the source. **Existing playlist** keeps the playable songs in a playlist you already manage. Allstarr never takes over a playlist just because its name matches.
   - **Keep downloaded copies** saves permanent copies of the external songs Allstarr can download. It's off by default. Songs in your library are already permanent.

![Library → Playlists: imported playlists with their source and how many songs come from your library, then the mixes shown in your apps](images/guide-playlists.webp)

![The Import playlist dialog at Options and review: Keep in sync is chosen, daily at 3:00 AM, into a new playlist](images/guide-import-playlist.webp)

**Import playlist → From a file** brings in a playlist saved as a file, up to 2 MB. That can be a CSV, TSV or text file (such as Exportify's Spotify CSV, any table with a header row, or one `Artist - Title` per line), an M3U or M3U8 playlist, or JSON (including Allstarr's own export). Allstarr reads the file and shows you the songs it found before anything is imported. For a table, check under **Columns** which column holds the title, artist, album, length, ISRC and link, and fix any it guessed wrong. Lines that don't name a song are left out. Name the playlist and choose **Import playlist**: it's imported once as a new playlist, and its songs are matched like any other import's.

After the import, songs Allstarr is unsure about wait for you in [Matches](#matches), and songs with no match show as not playable in the playlist's details. Through Allstarr, your apps play the playlist with its service songs. The copy stored in your media server only holds songs from your library, so it still works if you open it without Allstarr. Liked Songs (on Apple Music, Library songs) has no cover of its own, so on Jellyfin its playlist gets the same heart cover the dashboard shows. A playlist Allstarr made for you gets it by itself. One you linked to a playlist you already had keeps the picture it has until you turn on **Set the playlist's cover** in the playlist's details. If you give the playlist another picture in Jellyfin after that, later syncs keep yours.

Open a playlist to see its songs and details. A song that plays from your library has a play button on its cover: it plays 30 seconds of your own file, so you can hear which version it is. That doesn't count as a play. The songs [Matches](#matches) suggests from your library have it too.

The playlist's **Actions** menu has:

- **Refresh source** to read the playlist from its service again. Listeners can do that once every two minutes.
- **Export → Playlist…** to download the playlist's songs in order as **M3U8** (a playlist file music players can open), **CSV** or **JSON**. You can export a playlist once its first update has finished.
- **Export → Missing songs as CSV** or **as JSON** to download the songs that have nothing to play, in source order.
- **Rematch playlist songs** to look again at the songs in all your playlists that have no match or an out-of-date one. Songs you chose yourself stay as they are.
- **Add streaming songs to library…** to add the songs that only play from a service to your own library. You see the list first; see [To library](#to-library).
- **Stop syncing, keep playlist…** to turn it into an ordinary playlist in your media server that you add to yourself. The songs from your library stay in it; streaming-only songs, which were never stored there, no longer show.
- **Edit settings** for the schedule and sync options, and **Pause** to stop automatic updates.

**Update now**, at the bottom of the details, checks the source for changes right away.

**Remove from apps**, at the bottom of a playlist Allstarr keeps in sync with Jellyfin, stops syncing and takes the playlist out of your music apps. The source playlist, your matches and your settings stay. The confirmation lists any songs you added yourself in Jellyfin. **Undo**, or importing the same playlist again with **Keep in sync**, brings it back with its name, artwork, order and the songs you added.

In a playlist Allstarr keeps in sync, the source sets the order. A song that's in the source playlist takes its place in the source's order, even if it was in your media-server playlist before you linked it or you added it from an app. If the playlist has another file of that song but not the one Allstarr matched, Allstarr swaps it for the matched one, so each source song appears once. Songs you added yourself that the source doesn't have come after the source's songs, and the playlist's details label them as added in your media server.

Two rules decide what happens to songs that aren't in the source any more, or never were. An administrator can change them for each playlist in **Activity → Tasks**, under **Update rules**:

- **Drop songs the source drops** takes a song out once the source no longer has it. A song that now plays from a service instead of your library also leaves the media-server playlist; your apps still play it in its place through Allstarr.
- **Keep songs added in your app** keeps the songs that aren't in the source. They stay after the source's songs, in the order you put them. A second copy of a song that's in the source counts as one of yours.

Who can see an imported playlist follows your media server's playlist permissions. Each listener plays external songs through the accounts available to them, so a song can be playable for one person and not for another. To change sharing, use your media-server app; Allstarr doesn't keep its own share list.

#### Allow playlist editing

Allstarr needs your permission before it can reorder or remove songs in your media-server playlists.

- **Jellyfin:** in **Sources → My accounts**, **Playlist editing in Jellyfin** shows whether you've allowed it. Choose **Allow editing** and enter your Jellyfin password once. Allstarr keeps a sign-in token, never your password. **Remove** takes it away again. Without it, Allstarr uses the media-server access an administrator set up, if there is one.
- **Subsonic:** in **Sources → My accounts**, **Subsonic access** works the same way. Choose **Allow Subsonic access** and enter your Subsonic password, or **Revoke access** to take it back. Allstarr then forgets the password, and it can't read your library in the background or update your synced playlists until you allow it again.

### Smart playlists

**Smart playlists** holds playlists that pick their own songs from rules you write, like "hearted, and last played more than 90 days ago" or "genre contains rock, year 1980 to 1989, version isn't live". **New smart playlist** opens the editor. If you don't have any yet, **Forgotten hearts**, **Recently added** and **Most played** give you ready-made rules to start from.

- **Rules** can test a song's title, artist, album artist, album, genre, year, length, the date it was added, your plays, when you last played it, whether and when you hearted it, explicit lyrics, where it comes from (your library or a service) and its version (live, remix, acoustic…). **Match** chooses whether a song needs all of the rules or just one of them. A **Playlist** rule takes in or keeps out the songs of another smart playlist.
- **Order and size** sorts the songs (shuffled changes once a day) and keeps the first ones up to a limit. With no limit, a playlist holds up to 1,000 songs.
- The **Preview** below the rules shows how many songs match right now and the first 50, and it changes as you edit. A song you marked **Never** stays out.
- **Designed mix** makes a fresh mix of 10 to 100 songs every day, or on one weekday, at an hour you choose, from shares of sources: artists you follow, similar artists, rediscoveries, hearted songs, your most played lately and songs you haven't played. In a designed mix the rules only keep songs out and are never loosened. When too few songs fit, **Widen the sources** borrows from the other sources.

Songs come from your libraries, and from service songs you've hearted or played. A smart playlist is worked out again when you save it, when your apps next list your playlists after you play or heart songs or the library changes (at most every 5 minutes), and once a day. **Refresh now** does it right away. With **In your apps** on, Jellyfin and Subsonic apps list it as a playlist you can play but can't change there. This switch doesn't depend on the household setting for adding mixes. Smart playlists are yours alone, up to 50 per listener.

### Matches

**Matches** shows how each song from your imported playlists plays. Use the filters **Needs a look**, **Matched by Allstarr**, **Chosen by you**, **No match** and **All**, or search by song, artist, album or playlist. The bar above them, its legend and the Matches card on Home count the same songs each filter lists.

Open a song to compare it with what actually plays, then:

![Matches with Needs a look selected and one song open: your playlist's version beside the Deezer version that plays, what differs, and a 99% library copy under Other choices](images/guide-matches.webp)

- Pick another candidate under **Other choices**, or use **Search for another version…** to search your library and services (**Manual only** sources included). Then choose **Use** *service* **version**. Administrators can save it for **Only you** or **Everyone in the household**. A personal choice beats a household choice, and a household choice beats automatic matching.
- **Nothing fits** rejects the current candidates.
- The **More** menu has **Rematch**, **Wrong lyrics?** and **Report a problem**.

Choose **Select** to act on several songs at once. **Rematch songs** (administrators only) re-runs automatic matching for every song, and your own choices and rejections stay. Saved choices survive playlist refreshes and restarts.

Administrators can switch the same page to **Artists** and, with Jellyfin, **Albums**. These say which artist or album on a service is the one in your library, so apps show them as one instead of two. Most link on their own: artists because they share songs with yours or MusicBrainz lists them as the same artist, albums because most of their songs match yours by title, version and length, or because the barcode is the one of the MusicBrainz release in your tags. Allstarr looks at new albums when you open **Albums**, a few seconds each, and **Check all albums again** looks once more at the ones it couldn't find.

What's left under **Needs a look** needs a person. Open an album to see what each side has that the other doesn't, then pick **Same album** or **Not the same**, for **Only you** or **Everyone in the household**. **Undo** takes an answer back. Your answer stays when you rename the album's folder, as long as its tags have a MusicBrainz release ID.

An album helps with its songs, too. If a playlist has a song under another title than your file, in another language for example, and both are at the same place on an album Allstarr is sure about, your file shows up as a suggestion under **Songs**.

Allstarr only accepts a match on its own when it's confident both are the same recording. A different version, like karaoke, an instrumental, a cover or a DJ-mix excerpt, isn't accepted on its own; I'd much rather it ask you than play the wrong thing. The surest sign is the recording code (ISRC). Jellyfin doesn't pass on the ones in your own files, so Allstarr reads them itself after a library scan, once your music folder is set under **Settings → Library → Where added songs go**. Among good matches, a song in your library wins; otherwise the streaming order in **Settings → Music sources** decides. If you want the details of how matching scores songs, they're in the [architecture overview](architecture/overview.md).

### To library

**To library** follows songs and albums on their way into your media-server library. Filter by **Active**, **Needs a look**, **Added** or **All**.

You can start an addition with **Add to library…** in a mix song's menu, or **Add streaming songs to library…** in a playlist's **Actions** menu (administrators can also start one from Kept). If you need approval, your request shows under **Waiting for approval** until an administrator approves or declines it; **Cancel request** withdraws it. Your own file naming and quality choices live in **Settings → Adding to the library**. Administrators set up the folder; see [Adding to your library](#adding-to-your-library).

When the household sets an allowance, **Your allowance** at the top shows how many additions and how much storage you've used in the window, and, once it's used up, when room frees up again. An addition past your allowance waits under **Waiting for your allowance** and starts by itself when there's room; **Cancel** withdraws it. If a song's download is waiting its turn on a paced service account, it says when it starts.

### Wanted

**Wanted** lists the songs Allstarr is still looking for: songs in your playlists that no service has (or can play right now), and songs a library addition couldn't add. They're grouped by playlist, with library additions last, and **All**, **Not found**, **Needs a look**, **Can't play** and **Adding stopped** narrow the list by why each one is there.

Allstarr tries each song again by itself: right away, then after 4 hours, a day and a week, then every week. If a turn falls due while a service is failing, it waits an hour for that service instead of counting as a try, and the song says what it's waiting for. **Try now** asks again straight away. Open a song to see why it's wanted, how often it was tried, when it was first seen, last tried and will next be tried, plus a link to its playlist or addition. Administrators can choose a **Listener** to see and retry that person's wanted songs.

### Move your music

<a id="import"></a>

**Move your music** moves a Spotify or Apple Music collection into Allstarr. Nothing changes in Apple Music or Spotify.

1. Pick **Apple Music** or **Spotify** and your connected account. If you haven't connected one yet, do that in **Sources** first.
2. Under **Choose what to bring**, pick **Liked Songs** (on Apple Music: **Library songs**), **Playlists**, **Albums** and **Artists**. Liked songs become hearts, albums get hearted, and artists get hearted and followed in **New releases**. **Make playlists in** your media server puts each playlist in your apps. **Choose individual collections** lets you pick single playlists and mark each one **Keep in sync**.
3. Choose **Start import**. Matching runs in the background and shows up in Activity. You only need to review the unsure songs, then see what came over under **Done**.

**Stop moving** stops an import. Anything already moved stays.

## For you

**For you** is private to your account and has five tabs.

![For you: the Made for you and Moods shelves, each mix with Add to apps or Remove from apps](images/guide-for-you.webp)

### Mixes

**For you** shows your mixes: **Made for you**, **Moods**, **Your mixes**, **From your services** and a shelf of **New releases**. Most mixes refresh every day; Long Lost, Uncharted and the moods get new songs on Mondays, and Just Dropped on Fridays. Made for you also holds a mix for this time of day (**Your Mornings**, **Your Afternoons**, **Your Evenings** or **Your Late Nights**, rebuilt as each part of the day begins), **This Week in** an earlier year once that week has enough of your listening, and **Your** year: your most played songs of the year from December, and of the year before until then. **Long Lost** brings back songs you played a lot, and hearted songs you played before, once you haven't played them for six months. **Together with** another listener shows up once you've both agreed to share a mix. Each song says whose pick it is, and either of you can stop sharing any time.

- Your music apps show four of them as playlists from the start: your first two blends, **Uncharted** and **Just Dropped**. A mix shows up there once it has songs.
- Use the **+** on any other mix, or **Add to apps** in its panel, to see it in your music apps too; a check mark means it's **In your apps**. **Remove from apps** takes it out, and the toast offers **Undo**. **Add all to apps** adds a whole shelf. If you see "Your admin hasn't allowed adding mixes", an administrator turned this off for the household.
- **Update now** refreshes a mix. Its last songs stay available while it refreshes, and if a refresh fails, you keep them.
- Playlists a connected service suggests appear under **From your services** before you add them. Allstarr looks for their songs on your services in the background, a few at a time, so a newly suggested one can take a while to fill up.
- **Start a mix** builds your own mix around a song or artist. It shows up under **Your mixes**.
- Each song's menu has **More like this**, **Not for me**, **Don't play this artist** and **Add to library…**.
- **How this mix is made** explains the recipe: which plays it used, how many songs it looked at, how many it kept, and how many came from your music versus your services.

Each recipe draws on your own listening and fills in from your services when it runs short. Mood mixes (Chill, Focus, Workout, Party and Sleep) use sound analysis when your administrator has connected AudioMuse, and song tags otherwise. Each one needs 25 fitting songs before it's ready.

### New releases

**New releases** lists new music from artists you follow. Open **Following** to see and find artists, or use the menu for **Follow my top artists** and **Follow artists from my hearts**. Filter by **Albums**, **EPs** or **Singles**. Open a release for **Add to apps** or **Dismiss release**. Just Dropped collects new releases every Friday.

The list is kept short on purpose. Deluxe, clean and remastered editions of a release are shown once, under the standard edition (open **other editions** on its card to see them). A single whose songs you already have on an album or in your library is left out. Live, remix and compilation releases are left out too, unless you include them in an artist's own rule.

Each followed artist uses the household rule until you give it one of its own. In **Following**, choose **Rule** beside an artist to pick whether its new releases are only listed or also added to your library, which kinds get added (albums, EPs, singles), and whether live recordings, remixes and compilations are included. The preview shows which of the artist's releases from the last year the rule would add or list, and which it would skip and why. Adding starts when you save; releases that are already out aren't added.

**Labels** follows record labels: search MusicBrainz for a label, and its official releases from the last two months join the inbox. Labels are checked once a day.

**Coming up** lists announced releases from artists you follow, with their day (or just the month, while the day isn't announced yet). Turn on **Add when it's out** to have a release added to your library once it's out. **Subscribe in your calendar app** gives you a private calendar address for these releases to copy into your calendar app. **Make a new address** stops the old one from working.

### Your taste

**Your taste** shows what Allstarr has picked up from your listening. Under **Steer your mixes**, tap a style or artist to hear more or less of it, for **Today only** or **Until I change it**, or hide it. **Private listening (pause learning)** stops learning without forgetting what it already knows. Plays while it's on stay in your history (and so in smart playlist rules), but they don't shape your mixes, taste or Recap. Under **Mix rules**, **Playlists that count** lets you leave a playlist out the same way, which is handy for sleep, children's or party music: its songs stay in history but don't count toward mixes, taste or Recap, wherever you play them. Christmas and other seasonal songs stay out of mixes outside 15 November to 6 January (no carols in July); if the rules miss one, choose **Only in season** from that song's menu in a mix. **Mixes together** turns on a shared mix with another listener, made once you've both agreed. **Reset taste** starts over. **See the details** shows your recent (**Lately**) and long-term (**Usually**) preferences.

### Recap

**Recap** shows your plays, top songs and artists, and listening streaks for **Last 7 days**, **Last 30 days**, **This year**, **All time** or **Past years**. Its story card shows the first song you played in the period and your biggest month. Listening time is an estimate based on song lengths.

### Import listening history

Open **For you → Recap → Bring in your history → Import history** and choose one or more files. Allstarr reads exports from Spotify (request **Extended streaming history** in Spotify's privacy settings, or import the basic **Account data** export), YouTube Music (a Google Takeout of **YouTube and YouTube Music** history in JSON), Apple (request a copy of your Apple Media Services information and import the ZIP), Last.fm, ListenBrainz, Maloja and Koito. Spotify's basic export only dates plays to the minute, and Takeout keeps no song lengths, so a play from those files within 90 seconds (Spotify) or 4 minutes (YouTube Music) of the same song already in your history only counts once. Files can be up to 500 MB, unless your administrator set a lower limit.

Look over each file's preview before you confirm it. Imports run in the background and never scrobble, download music or create hearts. Imported plays show up in Recap at their original dates. **Use imported history** in **Your taste** decides whether they shape your long-term taste; it's on by default. Deleting an import removes its plays.

### History

**History** lists every play in your history, newest first: songs played through Allstarr and imported history alike. **Not matched** marks a play Allstarr hasn't tied to a song yet. Open a play to fix its title, artist, album or the time it was played; a corrected song gets matched again, and Recap, taste and mixes follow along. **Remove play** takes a play out of your history after you confirm. Scrobbles already sent to Last.fm or ListenBrainz stay there, unfortunately.

## Lyrics

Music apps get lyrics from the sources your administrator set in **Settings → Music sources → Lyrics**, tried in that order. The order can include lyrics saved next to kept copies, and your media server's own lyrics.

To fix a song's lyrics, open it in **Matches** and choose **Wrong lyrics?**. Preview each source, then choose **Use this source for this recording**. This saves a source, not the words themselves, so if the source goes away, Allstarr goes back to the normal order. Administrators can save the choice for **Only you** or **Everyone in the household**. **Use household default** or **Use automatic selection** removes a saved choice.

The sources, their order and how each one works are in [lyrics sources](operations/lyrics.md).

## Favorites and kept songs

Hearting a service song in your app saves it to your favorites. By default, Allstarr also saves a permanent copy (a kept copy) using an account you can use, so the song keeps playing even if that account gets disconnected later. A song that's already in your library isn't downloaded again, and if someone else in the household already kept a copy, that one is reused.

Your saved service songs show up in your app's favorites views (Jellyfin favorites, Subsonic starred lists), next to your library favorites. Removing the heart cancels any pending work and releases your hold on the copy. Once nothing holds a kept copy any more, it's deleted after a 24-hour grace period, and hearting it again in that time keeps it.

With the default setting, hearting never puts music in your media-server library, retags files or sends a love to Last.fm. To add a song to the library, use [To library](#to-library).

Kept copies, library additions and playlist keeps take turns on each service account, so a big keep doesn't get the account flagged. By default, Qobuz and Deezer start a download at most every 30 seconds and 400 a day, Apple Music every 60 seconds and 200 a day, and extensions aren't paced. A song waiting its turn shows when it starts, and waiting songs keep their place through restarts. Administrators can change the gap between starts and the daily limit for each service in **Settings → Library → Download pacing**, where 0 switches either one off and **Use default** goes back to the default. The card also shows each account's last and next start, how many downloads are waiting and how many started today. Playback is never paced. When a service has an outage, downloads wait for it instead of failing, and a song is never marked as unavailable just because its service couldn't be asked.

If a paid account drops to a free tier or a lower plan (it starts sending previews, or lossy files where lossless was set), Allstarr stops downloading from it rather than saving worse files, and says why on the affected keeps and additions. Downloads pick up again by themselves once the account is signed in again, or when an administrator chooses **Resume** on the account in **Settings → Library → Download pacing**. Allstarr also refuses a lossless file that's mostly silence for its length, which is what a preview or a cut file padded out looks like.

## Scrobbling

Connect Last.fm, ListenBrainz, multi-scrobbler or Koito in **Sources → My accounts**. Each listener connects their own. Songs streamed through Allstarr are always scrobbled; songs from your own library are only scrobbled if your administrator turned that on.

Listens that couldn't be sent show at the top of **My accounts**. **Retry all** sends them again, and **Sign in again** fixes an expired sign-in first. If a listen may already have made it, check the service's history and choose **Already in history** or **Retry**. **Confirm destination** picks the account for older listens. Queued listens never move to a different account on their own.

Delivery and repair are covered in [scrobble delivery and recovery](operations/scrobbling.md).

## Activity

**Activity** shows what Allstarr has been up to for you.

![Activity → Events: today's finished work, such as a playlist update, a kept song, a scrobble, a match and a mix refresh, each with its time](images/guide-activity.webp)

- **Events** lists finished work by song or playlist, with its source and result. Routine upkeep only shows up when it fails. Open an entry for its details and what to do next.
- **Plays** lists what you played, where it played from and how long it took to start. Filter by **Played**, **Stopped**, **Problems** or **Slow starts**. Open a play for **Wrong song?**, **Look for it again**, **Report a problem** or **Copy diagnostics**.

Administrators also see **Jobs** (running, waiting, failed and finished work, with **Cancel job…**), **Tasks** (playlist schedules, health checks and backups, with **Run now**) and **Reports**. **Mine** and **Everyone** switch between your own work and the household's.

A task that couldn't start tells you why. **Skipped** means its service account or listener is turned off, or the account can't be used for it; once that changes, the task runs again on its normal schedule. **Needs attention** means the run failed to start; the task tries again after a wait that grows each time, up to six hours. Either way, other tasks keep running.

## Listening settings

<a id="listening-preferences"></a>

Open your name in the sidebar, or **More → Listening settings** on a phone. These choices are yours alone, and they work in both Jellyfin and Subsonic apps. Changes save as you make them.

- **Explicit songs:** **All**, **Hide clean/edited versions** (keeps naturally clean, explicit and unrated songs) or **Clean only** (also hides songs whose rating isn't known). An administrator can lock you to Clean only.
- **Mark external songs** shows **[A]**, and **Mark explicit songs** shows **[E]**. Both are on by default.
- **Playback start:** **Fast start** goes for the quickest lossless source, **Balanced** (the default) favors quality as long as songs still start within about three seconds, and **Best quality** always goes for the highest quality. Between services of the same quality, whichever has been starting soonest goes first; if none has been timed yet, your household's service order decides. A service that keeps failing your plays drops behind the ones that work, and moves back up once it plays songs again. Until a service has shown it can be relied on, Allstarr asks another one at the same time and plays whichever answers first.
- **Quality limit** can be lower than the household's limit, but not higher. It applies to everything you play, your own library included.
- **Your music libraries** (shown when there are several) picks the libraries your mixes, autoplay and search draw from, in every app. If a streaming song's only copy in your library sits in a library you left out, it shows as the streaming song.
- **Starting artists** gives a new listener's mixes somewhere to start. Uncharted and the mood mixes grow from the artists you play most, and until you've played enough, they start from up to ten artists you pick here (or from the charts, if you pick none). Type a name to see matching artists, or add it as written.
- **Reset to household defaults** drops your choices.

To see your changes, reload search results, playlists or queues in your app.

There are a few more settings for you under **Settings**: **Appearance** (theme on this device), **Adding to the library** (your own file naming, quality and tags for library copies) and **Alerts** (where Allstarr tells you when your own accounts need attention, and the good news you choose, by ntfy, Discord, Telegram, Gotify or webhook).

## Report a problem

You'll find **Report a problem** in the sidebar, on Home's now-playing card, in a playlist song's details, in Matches, and on a play in Activity. Choose what went wrong (**Won't play**, **Can't seek**, **Wrong song**, **Wrong lyrics**, **Wrong details** or **Something else**) and add a short note with the app and what you tried. Please leave out passwords, tokens and private links!

A report started from a song includes its details, such as the saved match and where it played from. Reports stay inside Allstarr for your administrator. Reporting doesn't change a match or lyrics by itself.

## For administrators

### First setup

1. Start the stack as the [quick start](../README.md#quick-start) shows, then open the dashboard.
2. Under **Connect your media server**, choose **Jellyfin** or **Subsonic**, enter its address and sign in as a media-server administrator. The address has to work from inside the container, such as `http://host.docker.internal:8096` for Jellyfin on the same host. Media servers Allstarr can reach are offered as choices that fill in the type and address for you. On Jellyfin, leave **Let Allstarr tell Jellyfin when it adds songs** on (the default) so Allstarr can index your library and keep playlists in sync. On Subsonic, leave **Allow Subsonic access** on (the default) for the same reason; Allstarr then keeps that account's password, encrypted. Otherwise the password is thrown away. The connection is saved in the data folder and Allstarr restarts. If setup can't reach the server, see [troubleshooting](operations/troubleshooting.md#setup-cant-reach-the-media-server).
3. When Allstarr is back, you're still signed in with the administrator account you just used (if it couldn't keep that sign-in, it asks for the same account once more). **Set up Allstarr** then has three steps: **Your media server**, which is done by now, **Choose your sources** and **Connect your music apps**. Choose **Continue** or **Skip for now** on each; your progress is saved for your account. **Finish setup** skips what's left. You can reopen the guide any time from **Settings → Setup guide**, or **Continue setup** on Home, and nothing gets reset. Everything else has a default, so change it when you feel like it: sound quality and lyrics in **Settings**, playlists in **Library**, scrobbling in **Sources**.
4. In **Choose your sources**, connect the services you have. You can add more later in **Sources**, and set their order in **Settings → Music sources**. If you don't have a streaming account of your own, the step asks whether to use the SpotiFLAC extension catalog (now published as [Mornye](https://github.com/mornyeapp/Mornye-Extension)): choose **Yes, add this catalog**, then install the services you want from it. Please keep in mind that other people make these extensions, not Allstarr, and each one shows what it may do before it's turned on. Some, such as Deezer and Tidal, sign in through a check page. Allstarr's sign-in helper handles that by itself, and only if it can't does their page under **Sources** show you how to finish it by hand. Once you turn one on, the step lists it under **Added to your sources** with what it adds, and one you downloaded but haven't reviewed yet shows as **Not on yet**, with a link to its review under **Sources**.
5. **Connect your music apps** shows the server address, username and app type to enter in a music app. If you opened the dashboard at your server's own address, it suggests the address for you: choose **Use this address**. Otherwise enter it under **Music-client address**, usually `http://<your server>:5274` or your HTTPS address. With Jellyfin, turn on **Apps built for Allstarr** here if somebody uses one, like Songbird. Each listener then sees it in their own settings, and you can change it in **Settings → Apps**.
6. I'd suggest testing ordinary library playback in a music app before you add playlists or services.

![First start: Connect your media server, with a found Jellyfin server selected, its address filled in, and empty administrator sign-in fields](images/guide-setup-connect.webp)

![The setup guide at step 2 of 3, Choose your sources, with the offer to add the SpotiFLAC extension catalog](images/guide-setup-guide.webp)

Upgrading from version 2? Keep your Compose file and `.env`, and start the new image. Version 3 imports your old settings by itself on its first start, before it opens its ports, and restarts once, so your music apps keep working. After you sign in, Home says your Allstarr 2 settings were brought over, until you look at them. **See what was imported** opens the setup guide's **Review previous settings** step, which shows what was imported and which accounts need you. The guide's last step, **Finish the upgrade**, lists anything still left. A Subsonic server can't tell Allstarr who its administrator is, so there the personal Last.fm and ListenBrainz accounts, Spotify playlists and kept songs wait until an administrator runs the import from that step. On Subsonic, the library index also needs one listener's permission to keep their password, encrypted: tick **Allow Subsonic access** when you connect the server during setup or when you sign in, or allow it later in **Sources → Accounts**. Until one listener has, the setup guide says so above every step. See [upgrade from version 2](operations/deployment-profiles.md#upgrade-from-version-2) and [legacy `.env` import](operations/legacy-env-import.md).

### Sources

<a id="integrations"></a>

**Sources** has two tabs.

- **Services** lists every service Allstarr can use: built-in ones, public ones and installed extensions. Filter by **Needs a look**, **In use**, **Off** or **All**. **Add extension** installs an extension from a catalog, or from a download link with its SHA-256 checksum, and lets you review its access before you enable it. The top of the page counts the services in use: how many are working (their checks pass) and how many are ready to use (nothing wrong, but nothing to check yet, or used only when you pick them). When two services share a name, such as the built-in Deezer and the Deezer extension, each says where it comes from: **Deezer · built-in** and **Deezer · extension**.
- **Accounts** lists every saved account. Listens that couldn't be scrobbled show at the top.

A quick bit of vocabulary: a service is something Allstarr can talk to, and an account is a saved sign-in for a service, along with who may use it. Extensions add services.

![Sources → Services: ten services in use, built-in and extensions, each marked Working or Available](images/guide-sources.webp)

Open a service to see:

- **Use this source**: **Everyone** sets the household default, and each listener can override it under **Just you**.
- **Last 30 checks**, and under **Automatic routing**, any pause after repeated failures, with **Resume now**. An extension whose sign-in has to be verified again is paused after its first refusal, for five minutes or until the sign-in helper (or you, from its **Sign-in** section) verifies it and its next check passes. Other sources keep playing during a pause, and a song found at another source plays from there.
- **Settings, accounts and tests**: **Connect account**, **Measure playback start** and any **Server settings**.

Every service and account says one word: **Working**, **Partly working**, **Sign in needed**, **Not working**, **Off** or **Not checked yet**, with a line saying what does and doesn't work ("Streaming isn't working. Metadata and Playlists work."). A service can also say **Available** (in use, with nothing to check) or **Manual only**. Who can use an account reads **Everyone in the household**, **Only you** or **Only** and a name.

Opening a page never runs a check; **Check again** does. It tries every capability of the account at once and answers within about 30 seconds; a capability that takes longer shows as timed out. It doesn't time a play: **Measure playback start** does that. A new sign-in is checked straight away, and an older "sign in again" result no longer shows once you've signed in.

Did an update make an extension worse? Allstarr keeps the version the last update replaced. Open it in **Services**, then **Settings, accounts and tests**, and choose **Go back to version …** in the menu of its **Extension** card. You review its access and turn it on, just like an update, and its accounts and settings stay. Allstarr won't offer the version you left again, only versions after it (**Update to version … anyway** in the same menu brings it back if you want it). If the kept version can't be used any more, Allstarr says so and leaves the running one alone. Only one earlier version is kept, so there's no going back twice.

Don't want to update extensions by hand? On that same card, turn on **Update by itself**. Once a day, Allstarr looks in the catalog that extension came from and takes a newer version, after the same checks as an update by hand. It waits while anything plays, downloads or searches through the extension. It's off until you turn it on, and for extensions you add later there's **New extensions update by themselves** under **Add extension → Manage catalogs**.

- A version that asks for anything you haven't approved, like a new address, a saved setting or a sign-in, never installs itself. The extension says "Update needs your review", and the version you have keeps running until you've looked at it.
- If a new version doesn't pass its checks or doesn't start, the one you have stays, or comes back by itself. Allstarr never tries the bad version again, only versions after it.
- A version you went back from isn't installed again either.
- **Activity** shows every administrator what happened, with both versions, and **Go back to version …** works on these updates like on any other.

Before you turn it on, know what it means: you won't see a new version before it runs, so only do this for a catalog you trust.

When an extension moves to another catalog, it gets a new connection, and Allstarr removes the one it had made for the old catalog. A connection you added yourself stays: it shows as a quiet card that says "Left over from an older catalog. Allstarr doesn't use it.", and **Remove…** on that card deletes it.

To connect a service:

1. Open it in **Sources → Services**.
2. Choose **Connect account**, or fill in its **Server settings** if it has some.
3. Under **Who can use it?**, pick the smallest audience that needs it: **Only you** (a Personal account), or **Everyone in the household** (a Shared one).
4. Save, then test it.

**Sources → Accounts → Connect account** works the same way from the other side: pick the service first, then the account details.

If the sign-in you have for a service stopped working, **Connect account** replaces it. Choose **Add another account instead** to keep both. Until you sign in again, Allstarr uses the household's account for search, playing, downloads and lyrics if there's one that works. Your playlists wait for your own account.

![The Connect an account dialog at step 1, Service, offering Last.fm, ListenBrainz and Spotify](images/guide-connect-service.webp)

Saved passwords and keys are never shown again. If you leave a secret field blank while editing, the saved one is kept.

A listener's own Personal account is used before a Shared one. Listeners manage their own Personal accounts; administrators manage Shared accounts and can assign a Personal account to a listener. Listeners can connect their own accounts unless you turn off **Listeners can connect their own accounts** in **Settings → Music sources**.

**Edit access** changes an account's audience. Sharing an account lets everyone use it (and its service limits). Making it Personal again stops new use, but it can't take back audio that was already played. There's more in [configuration](operations/configuration.md).

Some services have their own setup:

- **Apple Music** has a short checklist: connect the Apple Music account, then sign in for playback with the same Apple account. See [Apple setup](operations/apple-download-provider.md).
- **SpicyLyrics** needs a free key: choose **Get a free API key**, then **Connect account**.
- Extensions that need a verified sign-in show a **Sign in** step on their account. See the [extension SDK](extensions/sdk-v1.md).
- The people behind Mornye's extensions give their Ko-fi and Patreon supporters a sign-in of their own. So far only their Apple Music extension does more with it: lossless is for supporters. If you're one, open that extension in **Services** and choose **Use a supporter email**. Type the email you donate with, then the code they send you. Allstarr sends the email to their service only and keeps it encrypted, so next time you only need a new code. **Forget this email** removes it. If the code doesn't come, **Use their page instead** does the same on their website.

### Settings

Settings save as you change them. Settings marked **Restarts Allstarr** restart it when saved. **Find a setting** at the top searches every setting. Each page says whether it affects **Just you**, **Everyone** or **This server**.

**Sound quality**

![Settings → Sound quality: the household quality slider set to CD lossless, and What each source sends](images/guide-settings-sound-quality.webp)

- **Audio quality** is the household ceiling for what services send. Songs in your own library play and download as they are, and a music app's own quality setting is always followed. **What each source sends** shows what each service is asked for and what it actually delivered. Songs you add to your library have a setting of their own, **Quality of added songs** in **Settings → Library**.
- **Playback start for everyone** is the default listeners start from.

**Music sources**

- The tabs **Search**, **Downloads**, **Streaming**, **Playlists** and **Lyrics** each hold a source order. Drag to reorder, or use **Sort by score** to order sources by their measured score. Your library always plays first when it has the song.
- When two sources list the same song from one service, such as the Deezer extension and the built-in Deezer, search shows it once, as the source higher in the **Search** order lists it, so apps that remember songs (queues, hearts) keep finding the same one. A song Allstarr already knows keeps the entry it has, whichever source answers. A new one is named by the first source in the **Search** order, and the other sources that have it become more ways to play it.
- **Lyrics** has **Translate lyrics for apps** and an optional LibreTranslate address. **Save a chosen lyrics version to the song's file** writes an administrator's pick for a library song into the file's lyrics tags, for everyone. It's off by default. See [lyrics sources](operations/lyrics.md#saving-a-chosen-version-to-the-songs-file).
- **Listeners can connect their own accounts** is on by default. Turning it off stops new listener accounts; existing ones keep working.

**Library**

- **Libraries to use** picks which media-server libraries Allstarr reads. Changes apply without a restart.
- **Prefer your own music when unsure** favors your library among matches that aren't certain. It never raises a match's confidence.
- The [Adding to your library](#adding-to-your-library) settings live here too.
- **Imported playlists** and **Folders** hold playlist matching and download paths.

**Apps**

- **Apps built for Allstarr** lets signed-in apps use Allstarr's extra features, such as song details, synced lyrics and mixes. It's off until you turn it on, here or in the setup guide. When such an app tries to connect while it's off, Home tells you and offers to turn it on. The apps sign in with the same media-server account as any other music app. It needs Jellyfin. See the [client API](api/README.md).
- **Music-client address** is the address listeners use in their apps. **Connect a music app**, below it and in each listener's settings, shows it along with their username.
- **Websites that may use the API** lists the browser addresses allowed to call Allstarr. Leave it empty to let any web app connect, as Jellyfin and Navidrome do; once you list addresses, only those can. See [a web app reports a network error](operations/troubleshooting.md#a-web-app-reports-a-network-error).

**Mixes and discovery**

- **AudioMuse** connects sound analysis. Choose **Set up** and enter its address and API key. Mood mixes, mixes started from a library song, and **Your sound** in Your taste all use it. See [AudioMuse](operations/audiomuse.md).
- **Let listeners add mixes to their apps** is on by default. It only covers mixes; each smart playlist has its own **In your apps** switch.
- Similar-song fallbacks from Last.fm, ListenBrainz and Deezer, used in that order when a service has no suggestions. They also supply the tag charts behind mood and daily mixes. ListenBrainz and Deezer need no account; Last.fm needs an API key from an account with Last.fm Pro. **How each source answered last** shows whether each one is working, resting after too many requests, refusing, or needs an account; it starts fresh when Allstarr restarts.

**History and scrobbling**

- **Scrobble songs from your own library** is off by default. If your media server already scrobbles them, leave it off so each play only counts once.
- **Activity history** sets how long Activity keeps records.

**People and sign-in**

- **Listeners** lists everyone with their recent plays. Open a listener to turn on **Clean only, locked**, or, when trusted listeners may add songs, **Adds to the library without approval**. **See their activity** opens their plays.
- **Explicit songs for everyone** sets the household filter.
- **Media-server access** (Jellyfin) keeps playlist sync and library scans working when nobody is signed in. Choose **Change access**, then **Verify access** with a Jellyfin administrator sign-in; this restarts Allstarr. On Subsonic, each listener grants access themselves.
- **Playlist editing** shows how many listeners allowed Allstarr to change their own playlists, and **If a listener hasn't allowed it** says that the media-server access above is used for the rest.
- **Single sign-on** connects an OpenID Connect provider. **Save and restart** applies it. See [OIDC login](operations/webui-access.md).
- **Signing in** has **Sign in with media-server password**. Turn it off to allow only single sign-on; your music apps aren't affected. It can only go off once SSO works for you and you're signed in with it, and everyone signed in with a password is signed out. The same card shows your own SSO link with **Disconnect…**. See [only allow single sign-on](operations/webui-access.md#only-allow-single-sign-on).
- **Network** shows which networks can reach the dashboard. These are set in Compose or `.env`.

**Alerts**

**Open problems** lists what needs attention right now. **Household alerts** sends problems and chosen good news to ntfy, Discord, Telegram, Gotify, Apprise or a webhook; listeners add their own channels for their own accounts and their own news. A channel's **Events** button picks which problems and good news it sends, and it can also send an example of any good-news event. **Recent deliveries** lists what was sent and how many pieces of news each message gathered. **Low disk space** sets the warning and critical limits. Use **Send test** in a channel's menu to check it, and **Send again** on a failed delivery once you've fixed its channel. [Alerts and notifications](operations/notifications.md) has the details.

**Storage and speed**

- **Song cache**: **Cache played songs** (on by default), **Maximum audio cache (GiB)** (2 GiB by default) and **Keep cached songs for (hours)** (72 by default).
- **Speed**: **Provider streams per listener** (6 by default), **Concurrent media conversions** (2 by default) and **Search wait for music services (ms)**, which artist pages, mixes and matching use.
- **Advanced: cache times, file checks and cleanup** holds cache times, **Saved-file verification**, cache cleanup and **App search wait after the library (ms)**. That last one is how long a Jellyfin or Subsonic app's search waits for music services once your library has answered (300 by default). When your library doesn't fill the page and no service has answered yet, as on the first search for something new, the search waits up to three and a half seconds for the first service with results. Services that answer later show up when the same search is made again.

These limits apply to new work without a restart. When a limit is reached, new service requests get a busy answer instead of waiting forever; music from your library isn't affected. See [audio capacity and cleanup](operations/storage.md).

After copying a stopped installation's whole data folder, **Saved-file verification** shows its progress checking the kept and downloaded files, and lets you retry. You can follow along in **Activity → Everyone → Jobs**. Changed or missing files stay unavailable; verification never replaces their contents.

**Backups** and **Health**

See [Backups and health](#backups-and-health).

**Setup guide**

The setup checklist, and the import of your Allstarr 2 settings. When everything is done it just says **Setup finished**.

**Advanced**

- **Look up songs on your other services** asks link services such as song.link where else a song lives, so playback and lyrics can use your other services. It's off by default. The optional **MusicLink API key**, **song.link API key** and **SongPort API key** sit next to it.
- **Install extensions from outside your home network** is off by default.
- **Challenge solver URL** points to your own FlareSolverr or Byparr service, for example `http://flaresolverr:8191`, for sources behind Cloudflare checks. **Test** checks it. **Solver timeout** defaults to 60 seconds.
- **Music server** shows the media-server type. The deployment sets it.

**Credits**

Every service Allstarr asks, the projects it learned from or took code from, and every package inside it, each with a link and its license. Listeners see this page too.

The full list of what lives where, and what you can still set from Docker, is in [configuration](operations/configuration.md).

### Adding to your library

This works with Jellyfin only. With a Subsonic server such as Navidrome, the page says so and the rest of this section doesn't apply; songs you keep stay in Allstarr.

Allstarr needs write access to the music folder Jellyfin reads. Set that up in **Settings → Library → Where added songs go**. **Available** means a folder can be chosen; it doesn't mean new songs go there. When there are several, choose **Add songs here** on the one you want, and the chosen folder shows **Adds go here**. If there's only one accessible folder and no choice saved, Allstarr uses that one.

If the container can't reach the folder, mount it once, for example `- /path/to/music:/music` in Compose. The host path has to be the music folder on the machine running Allstarr; if Jellyfin runs somewhere else, make that folder reachable from the Allstarr host first. Choose **Set path**, enter the **Path inside Allstarr** (for example `/music`), then **Use this folder**. Allstarr checks that it can write there with a temporary file, then removes it.

`Promotion__AllowedBase` is optional. When it's set, approved folders must sit below that absolute directory inside the container. Paths that climb out of it, and symbolic links, are rejected. Allstarr only writes songs inside approved folders.

The rest of the page is a profile: the **Household default**, which listeners follow, or **Your profile**. If you have your own, the songs you add follow that one. When the two differ, a button copies one to the other, except for the folder and the file names.

- **Default unit**: **Just the song** (the default) or **Whole album**. **Remove kept copy** releases the kept copy once Jellyfin has the song; it's on unless you turn it off.
- **Who adds without approval**: **Admins and trusted listeners**, or **Admins**. Everyone else sends a request, which shows up in **To library** for you to **Approve and add** or **Decline…**.
- **Each listener's allowance** (household default only): **Limit what listeners add** caps how much one listener may add in a rolling **Window**, by **Additions** (an album counts as one), by **Storage**, or both. Additions past it wait and start by themselves when room frees up. Administrators have no allowance.
- **How added files are named**: **Autodetect** reads the chosen folder and resets the pattern to what it finds, but only when at least five songs are sampled and every one of them matches. Otherwise your pattern stays and you pick one yourself. Look over the examples, then choose **Use this naming pattern**. Changing the folder or pattern needs this confirmation again.
- **Quality of added songs** and **Tags and extras** set the lowest quality to add, the hi-res ceiling, lossy fallback, MusicBrainz tags, cover art, synced lyrics and ReplayGain.

With **MusicBrainz tags** on, Allstarr looks up the song's release on MusicBrainz by its ISRC (or by its title, artist and length, when the service gives no ISRC or MusicBrainz doesn't know it) and tags the file from it, the way a music tagger would: the MusicBrainz ids, sort names, label, barcode, release country, status and type, original date, and the album's name as MusicBrainz writes it (a service's "- EP" or "- Single" is dropped). The release has to agree with the service's album on name, track number and track count. When none does, the service's own tags are used. When MusicBrainz doesn't answer at all, the add waits at its tagging step and asks again every few minutes; after about ten minutes, it uses the service's own tags.

An added file gets the song's real cover, or none at all; a service's logo is never written as one. **Embedded cover size** sets how large the copy inside the file may be: 1,000 pixels a side unless you change it, or **Full size** to keep the service's own. `cover.jpg`, when you ask for one, is always full size.

Lyrics go into a song file twice. The tag every player and media server reads as lyrics holds them line by line, since that's the form all of them understand. Word-by-word timing goes into a tag of its own (`WORDLYRICS`), which Allstarr reads back from the file for its own apps, and into the `.lrc` file when you ask for one. Word times stay out of the usual tag because a media server that finds them there serves the lines mangled (Jellyfin drops the spaces between words). Once Jellyfin shows the new song, Allstarr hands it the word-by-word version directly, so apps connected straight to Jellyfin can show it too. Nothing extra is written to your music folder; a full metadata refresh of the song in Jellyfin goes back to the line-by-line lyrics from the file.

An album goes into your music folder whole. Songs that are ready wait for the rest, then they're all placed together, so Jellyfin never shows half an album. If some songs still can't be added after their tries, the others are placed and the addition names the songs still missing; the wanted list (**Library → Wanted**) tries those again.

Once the files are in place, a song by an artist you already have usually shows up in Jellyfin within a couple of seconds. A new artist takes longer, since Jellyfin has to go through the whole music library to find the new folder.

A song you deleted from your media server can be added again. The new file takes over the plays and matches of the one that's gone, and each listener's heart on the deleted copy is set again on the new one. The same happens when Jellyfin gives a moved, renamed or rescanned song a new id: hearts, play counts and last plays follow it within an index pass, but only when exactly one song still there is the same recording. Nobody gets a heart they didn't give. On Subsonic servers, only hearts follow, and only for listeners who saved their sign-in for playlists. Until then, a song deleted from Jellyfin stops counting as in your library within about a quarter of an hour (or right away, if it fails to play), and plays from your services where they have it.

Before adding, Allstarr checks the destination again:

- If a matching album folder already has a different year, choose the existing year or the source's year. Only the folder name changes, not the tags.
- If the existing album's layout doesn't fit the chosen pattern, adding stops until you choose a pattern that fits.
- A song missing a year or track number that the pattern uses can't be added. Allstarr first fetches the release's details; if they're still missing, choose a pattern without those fields, or add the song from another service. It never quietly drops the year or uses track `00`.

Kept songs stay playable and downloadable while adding to the library isn't set up. Existing kept copies keep their file names; naming changes only apply to new copies. Ownership and safety rules are in [adding songs to the backend library](operations/storage.md).

### Cached and kept songs

- **Cached** songs are temporary copies of songs played from services. By default they're kept for 72 hours after their last play, and the size limit can remove them sooner. Allstarr can fetch them again. A song shows up in Cached once its download finishes, even if you skipped it.
- **Kept** songs are permanent copies: from hearts, from playlists with **Keep downloaded copies**, or because someone chose **Keep**. Cache cleanup never removes them.

In **Library → Cached**, choose **Keep** on a song to move it to Kept without downloading it again. **Cache settings** opens **Settings → Storage and speed**.

In **Library → Kept**, **Add to library** starts an addition; choose **Only this song** or **Add album to library**. **Stop keeping** only removes your own Keep. Hearts, playlists and other listeners' Keeps still protect the file, and when the last one goes, the 24-hour grace period starts. **Delete kept copy…** removes it for everyone.

Neither folder is in the database backup, so please back up kept and downloaded music yourself! See [storage operations](operations/storage.md).

### Duplicate songs

**Library → Duplicates** lists songs your media-server library holds more than once. Each song shows why its copies count as one song: **Same ISRC** (the recording code in the tags, which Allstarr reads from your files when it can reach your music folder), **Same MusicBrainz recording**, **Identical audio**, or **Same title, artist and length** (within two seconds). Live takes, remixes and edits, other parts, other discs or tracks of the same album, and one file listed twice are never duplicates. The totals say how many copies Allstarr can move aside and how many are left for you; **Can move aside**, **Kept for you to decide** and **Held copies** narrow the list.

Open a song to see every copy, the kept one first, with its file, format, length, album, whether Allstarr added it and how often playlists use it. Each copy has a plan, and the reason for it:

- **Keep**: the copy a playlist uses, then one someone picked for a match, then the best format, then the album copy over a single.
- **Move aside**: a copy Allstarr added itself, which can go to the holding folder.
- **For you to decide**: a file that was already in your library. Allstarr never changes those; the reason names the file for you to delete or move yourself before rescanning the library.

**Move … aside…** checks the song again and shows, in the panel, exactly which files move and where: into `.allstarr-quarantine`, a hidden folder at the top of the library folder Allstarr adds songs to, along with each file's lyrics file. Media servers don't look there, so the copy leaves your library at the next scan. Playlists, matches, plays and hearts that used it switch to the kept copy. Nothing gets deleted. If the song changed since the list was made, nothing moves and the panel tells you so.

**Held copies** lists what was moved aside and when. **Restore** puts a copy back where it was; playlists, plays and hearts stay with the kept copy. Restoring is refused if another file has taken its place. Delete held copies from the holding folder yourself once you don't want them any more. The rules behind the list are in [duplicate songs](operations/storage.md#duplicate-songs).

### Damaged files

Sometimes a music file is broken in the middle: a few seconds can't be read, often after a bad copy or a tired disk. Some players skip that part. Others, every app that uses Apple's own player among them, take it for the end of the song and jump to the next one, which looks like the app's fault or mine.

So when somebody plays a song from your library, Allstarr reads its file once in the background and remembers whether parts of it are missing. If they are, **Library → Damaged** lists the song with the times that can't be read and where the file is, and **Activity → Events** shows **Damaged library file**. A file is checked again only after it changes, so putting a good copy in its place clears the mark the next time it's played; **Check again** does it right away. If you can live with a file as it is, hide it from the list in its **More** menu. Songs nobody plays aren't checked. Allstarr doesn't touch the file by itself: put in a fresh rip, or choose **Replace** to get the song [from one of your sources](#replacing-a-song).

I'd rather miss a damaged file than blame a good one. Some files don't say enough about themselves to be sure, and Allstarr keeps quiet about those. What it looks for in each format is in [damaged files](operations/storage.md#damaged-files).

### Replacing a song

Ever find out months later that you've got the clean version of a song? Or a bad rip, or just a recording you don't like as much? **Library → Replace songs** swaps your file for another version from your sources. Like adding songs, this works with Jellyfin only.

1. Choose **Replace a song** and find it in your library. You see what your file is: its sound, length and size.
2. Say what's wrong with it: it's clean, it's damaged, or you want another one. That decides which versions come first.
3. Look through the versions. Each shows its length, sound and size next to yours. Not every source says what it'll send; then you see what it usually sends and about how large that is.
4. Pick one. Allstarr downloads it, checks that it plays to the end and gives it proper tags, your album's cover and lyrics. You can play your own file while you wait.
5. Listen to both, next to the versions (below them on a phone). Switching between **Your file** and **New version** keeps your place in the song, and so does picking another version. The lyrics move along.
6. **Replace my file** makes the swap. Until you choose that, nothing in your library changes. **Keep my file** drops the whole thing.

Does it say that your file has the recording code of an explicit version? Then it may be explicit already, or somebody tagged it wrong. Listen before you swap.

Your old file isn't gone after that. It waits in a hidden holding folder, so **Put my old file back** undoes the swap. **Delete the old file** is the one step you can't take back, and Allstarr asks first. Playlists, plays and hearts stay with the song.

Allstarr needs to be allowed to write in that music folder; you set that up under **Settings → Library**. What happens to the files step by step is in [replaced songs](operations/storage.md#replaced-songs).

### Songs without lyrics, albums without a cover

**Library → Lyrics and covers** lists two things administrators usually find one at a time: **No lyrics**, the library songs your media server has no lyrics for, and **No cover**, the albums it has no picture for. The songs come from the last library scan, so right after an update the page may say that some haven't been checked yet. Instrumentals aren't listed: the ones that say so in their title, and the ones a lyrics source says have no words. A search on the page still finds them, in case a source is wrong.

Nothing is looked up until you ask. Open a row to look for that one, or choose **Find suggestions** for all the rows on screen. For a song you see the lyrics, where they came from and whether they're word timed, line timed or not timed. If they fit, choose **Approve these lyrics**; you can also tick several songs and approve them together. Only then does Allstarr write them: into the song's own file, exactly as you saw them, and to Jellyfin. If something goes wrong, the page says what happened and the song stays in the list. This works whether or not you save chosen versions to files (**Settings → Music sources → Lyrics**), and the file has to be in one of your music folders under **Settings → Library**. When a file already holds lyrics that Jellyfin never picked up, that's the suggestion, and approving just hands them over.

Covers are a suggestion only. Allstarr doesn't change the covers of albums you already have, so the page shows the picture with its size and where it came from, and leaves the last step to you: **Save picture**, put it in the album's folder under the name it gives you and scan your library, or upload it in Jellyfin under **Edit images**.

Subsonic servers don't say which songs have lyrics, so with one of those you only get **No cover**. Navidrome names a picture for every album, even one without a cover, so its albums never show up there.

### Backups and health

**Backups.** **Settings → Backups** shows the last verified backup, its size and the next run. Daily backups are on by default at **03:00 UTC**, keeping 14 daily, 8 weekly and 10 manual copies. You can change **Backup time (your time)**, which you enter in your own time zone and Allstarr saves in UTC, **Daily copies**, **Weekly copies**, the **Backup folder** and **Manual copies** in **Backup schedule**. **Back up now** makes a snapshot in the background; wait for it to finish before you **Download** it. A saved backup's **More** menu has **Restore…** and **Remove…**; removing deletes that backup's file from the backup folder.

A backup holds the database, your installed extensions and the encryption keys, including the keys that protect extension sign-ins, so PLEASE keep downloaded ZIP files private. Audio, kept songs and the track cache aren't included, so back those up separately. On a new server, extensions that need a sign-in ask for it again. A different backup folder must already exist inside the container; mount synchronized storage first.

To restore, choose **Restore…** on a saved backup or **Restore from a file**, then type `RESTORE`. You're offered **Back up the current state first**, and I'd take it. The restore takes effect the next time Allstarr restarts; it doesn't restart on its own, so choose **Restart now** on that page when it suits you. Details are in [storage operations](operations/storage.md).

**Health checks.** **Settings → Health** holds the checks, the support bundle and the one-off tests. Scheduled checks are off until you turn on **Enable scheduled checks**. They run every 30 minutes by default, and **Run now** works even with scheduling off.

- On Jellyfin, checks use the media-server access saved during setup and are read-only: server connection, library search, song details, an audio sample, seeking, artwork and lyrics. They don't create sessions, favorites or playlists.
- On Subsonic, checks need a dedicated non-administrator **Health listener**. Saving marks that listener as a test listener for good, so its plays are left out of history, mixes and scrobbles.

An optional **Webhook URL** gets an alert when the same step fails twice in a row, and a message when it passes again. App sign-in and service checks are separate: service checks live in **Sources**.

**New versions.** When a newer Allstarr is out, administrators see one line on Home with a link to its release notes. **Not now** hides that version for good; the next one shows again. **Settings → Health → Allstarr version** always has the version you run and the newest one. If you're on a finished version you only hear about finished versions, and on a beta or a release candidate about newer ones of those too. Allstarr finds out by asking GitHub once a day, which says nothing about your server, and it never updates itself. Turn off **Check for new versions** if you don't want it to ask. The details are in [new version check](operations/configuration.md#new-version-check).

**Support bundle** gathers the version, settings, health, recent errors and the last log lines for a bug report, with secrets, addresses and ids removed. Don't just take my word for that: open any part to read exactly what it holds, then **Download zip** to attach it.

Under **Tests**, **Test media pipeline** loads a song's details, its cover and a bit of audio once.

### Problem reports

**Activity → Reports** collects listeners' reports. Filter **New**, **Seen**, **Fixed** or **All**. Pick a **Status** and it saves straight away; a row's menu also has **Mark fixed**. **Review match** and **Review lyrics** open the song's match or lyrics when the report has them. Saving a match from a new report marks it **Seen**.

## Safety and recovery

A few habits I'd strongly recommend:

- Keep the dashboard on a trusted network or behind an authenticated proxy. See [dashboard access](operations/webui-access.md).
- Use a separate service account where a service allows it, and share accounts with the smallest audience.
- Look over the previews before imports, restores and bulk removals.
- Make and download a verified backup in **Settings → Backups** before an update.
- Back up your configuration, kept music, extension packages and optional service sign-ins separately; see [storage operations](operations/storage.md).

For exact procedures, see [configuration](operations/configuration.md), [storage operations](operations/storage.md) and [client compatibility](operations/client-compatibility.md).
