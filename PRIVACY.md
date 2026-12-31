# Privacy policy

Allstarr is software you run on your own server. This page explains what that means for your data: what the
Allstarr project collects (nothing at all!), what Allstarr keeps on your server, and what it sends to the services it
works with. It covers Allstarr version 3 and the project website.

## The Allstarr project collects nothing

Allstarr isn't a hosted service, and there are no accounts with the project. It has no telemetry, analytics or crash
reporting, and it never sends anything to the project or to me as its maintainer. Nobody working on Allstarr, me
included, can see your server, your music, your accounts or what you listen to. It does ask GitHub once a day whether a
newer version is out; what that request holds, and how to turn it off, is [below](#what-allstarr-sends-to-other-services).

The person who runs your Allstarr server (the administrator) is responsible for it and for the data on it. If you
listen through someone else's Allstarr, it's worth asking them how they look after it.

## What stays on your server

Allstarr keeps its data on the machine it runs on, almost all of it in its data folder:

- **A SQLite database** with the household's people (their media-server user ids and names), settings, listening
  history and imported history, favorites, playlists and their sync settings, song matches, mixes, problem reports,
  and an activity log that keeps about 30 days.
- **Service credentials** (account tokens, cookies, passwords and API keys you connect), encrypted with AES-GCM. The
  encryption keys are kept in the same data folder, in `keyring.json`.
- **Dashboard sign-ins**, protected with keys in the data folder's `data-protection` folder.
- **Caches** of songs, artwork and song details, and any music Allstarr saves for you (kept songs, downloads and
  songs added to your library).
- **Backups**, made every day by default. A backup holds the database and the encryption keys, so anyone with a backup
  can read the saved credentials: keep backups as private as the server itself.

Allstarr writes its logs only to the container's output, never to log files. Tokens, passwords, cookies, API keys and
similar values get replaced with `<redacted>` before a line is written, and support bundles are redacted the same
way.

Allstarr only ever reads your media server's own files; it never changes them. The two exceptions are both lyrics, and
both an administrator's choice: a pick is written to that song's lyrics tags with **Save a chosen lyrics version to the
song's file** on (it's off by default), and so are lyrics approved under **Library → Lyrics and covers** for a song that
has none.

## What Allstarr sends to other services

Allstarr works by talking to other services on your household's behalf. Each one sees your server's internet
address and what Allstarr asks it, and it handles that under its own privacy policy. Requests identify themselves as
Allstarr; MusicBrainz and ListenBrainz requests also carry the project's contact address, never yours.

**Your media server** (Jellyfin, or a Subsonic or OpenSubsonic server such as Navidrome) receives what your music
apps send through Allstarr, and Allstarr reads your library from it.

**On by default, with no account:**

- **Music catalogs that need no account** (Apple Music's public catalog, Deezer's public API, Monochrome) receive
  search text, and the title and artist of songs Allstarr looks up or plays.
- **Lyrics sources** (for example LRCLIB, Musixmatch, NetEase, QQ Music and the others listed in
  [lyrics sources](docs/operations/lyrics.md)) receive the title, artist, album, length and, for some, the ISRC of
  the song a music app asks lyrics for. Administrators choose and order these in **Settings → Music sources →
  Lyrics**.
- **MusicBrainz** receives recording codes (ISRCs) and MusicBrainz ids, to identify songs and find their genres.
- **VideoLAN** runs a copy of MusicBrainz, which gets some of those same requests so neither server is asked too often.
  Clear **Second metadata service URL** in **Sources → Services → MusicBrainz enrichment** and it isn't asked any more.
- **ListenBrainz and Deezer** receive song or artist ids and genres when Allstarr looks for similar songs for mixes
  and radio.
- **Source checks:** every few hours Allstarr checks that the sources it can use still answer, with a few sample
  songs. Some samples are songs the household played recently, so a source receives their title and artist.
- **GitHub**, once a day, is asked for the list of Allstarr's public releases, so administrators hear about a new
  version. Every installation sends the exact same request: it has no id, doesn't say which version you run, and calls
  itself just "Allstarr". GitHub sees your server's internet address, as any website would, and handles it under the
  [GitHub privacy statement](https://docs.github.com/site-policy/privacy-policies/github-general-privacy-statement); I
  see nothing. Turn off **Check for new versions** in **Settings → Health** and nothing is asked any more.

**Only when you connect or turn them on:**

- **Streaming services you connect** (such as Spotify, Deezer, Qobuz or Apple Music) receive your account's
  credentials for that service, search text, the songs you play or save, and requests for your playlists.
- **Extensions** an administrator installs receive search text and the details of songs they are asked to find,
  play or download. An extension can only reach the internet addresses it declares, which the administrator
  approves when installing it. Extension catalogs are fetched only from addresses the administrator adds; the
  setup guide offers one, and adds it only if you say yes. When an extension is set to update by itself, the catalog
  it came from is read once a day, and a newer version is downloaded from the address that catalog gives.
- **Scrobbling** to Last.fm, ListenBrainz or another scrobbler you connect sends the title, artist, album, length
  and time of each song you play, and the name of the music app you used.
- **Song links** (song.link and similar link services) are off by default. When turned on, they receive the song
  link you paste, or a song's ISRC, title and artist.
- **Public charts** you follow are read from Apple Music and Deezer.
- **The sign-in helper** (the `session-verifier` service, started with Allstarr) opens a private browser when a source
  needs a browser check. For Monochrome, which is on by default and needs no account, that's Monochrome's own check
  page, about twice a day. For an extension it's that extension's sign-in page. Each contacts that service and
  Cloudflare's challenge page.
- **The Apple download gateway** (an optional service, off by default) connects to Apple Music with the account you
  sign in to it with.
- **Lyrics translation**, used only by apps built for Allstarr's own client API, sends the lyric lines to Google
  Translate or MyMemory, or to a LibreTranslate server you set.
- **Alerts** go only to the destinations an administrator saves (ntfy, Discord, Telegram, Gotify, Apprise or a
  webhook), and contain the alert's text.
- **AudioMuse** and **single sign-on** connect only to the servers an administrator sets.

If you'd like Allstarr to use fewer services, set a source to **Off** on its page in **Sources** so it isn't used for
search, playback or lyrics, and connect only the accounts and extensions you want.

## Cookies

The dashboard sets only the cookies it needs to sign you in and protect its forms: a session cookie, a form
protection (CSRF) cookie, a short-lived cookie during single sign-on, and an optional cookie that remembers an
approved browser for dashboard access. None of them track you. The dashboard's fonts and icons are served by
Allstarr itself.

## This website

The project website is a static site hosted on GitHub Pages. It sets no cookies, has no analytics or tracking, and
loads nothing from other sites. GitHub, as the host, may log visits as described in the
[GitHub privacy statement](https://docs.github.com/site-policy/privacy-policies/github-general-privacy-statement).

## Changes and contact

I make changes to this policy in the open, so you can see every one in this file's history in the
[Allstarr repository](https://github.com/SoPat712/allstarr). If you have a question about privacy, write to
[allstarr@joshpatra.me](mailto:allstarr@joshpatra.me). To report a security problem, please follow the
[security policy](SECURITY.md).
