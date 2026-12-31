# Frequently asked questions

Short answers, each with a link to the full one. If something is broken right now, [troubleshooting](troubleshooting.md) is the better page.

## Before you install

### What is Allstarr, in one sentence?

A server you run at home that sits between your music apps and your Jellyfin or Subsonic server, and adds songs, playlists and mixes from the services you connect to the library you already have.

### Do I need a media server?

Yes. Allstarr sits in front of Jellyfin, or a Subsonic or OpenSubsonic server such as Navidrome. It has no library of its own to browse, and Plex isn't supported. If you don't have a media server yet, [start from nothing](deployment-profiles.md#start-from-nothing) sets up a new one along with Allstarr. [Supported Jellyfin versions](jellyfin-music-surface-v12.md#supported-jellyfin-versions) has the details.

### Can one Allstarr serve both Jellyfin and Subsonic?

No, each installation fronts one server. If you have both, run two installations, with separate data folders and ports.

### Do I need a paid streaming account?

No. Every service is optional, and with none connected your apps show your own library as before. The setup guide's **Choose your sources** step asks whether you want the SpotiFLAC extension catalog when you don't have an account of your own. What a service lets you do depends on your account and on the service, and neither is under my control. See [Sources](../user-guide.md#sources).

### Does it change my music files?

Your existing library files are only ever read, with three exceptions: [saving chosen lyrics to them](lyrics.md#saving-a-chosen-version-to-the-songs-file), which is off by default; the lyrics an administrator approves under [Library → Lyrics and covers](../user-guide.md#songs-without-lyrics-albums-without-a-cover); and a song an administrator [replaces with another version](../user-guide.md#replacing-a-song). The replaced file is kept in a holding folder until an administrator deletes it. Allstarr writes to its own data folder, and to a library folder only if an administrator approves one for added songs. See [adding to your library](../user-guide.md#adding-to-your-library).

### Do I need Redis, Valkey or a database server?

No. Version 3 keeps everything in SQLite inside its data folder. That folder has to be on local disk, not on NFS or SMB; see [storage](storage.md#the-data-folder).

### Does it send anything to the project?

No: no telemetry and no analytics. Once a day it asks GitHub for the list of Allstarr releases, so you hear about a new version; the request says nothing about your server, and you can [turn it off](configuration.md#new-version-check). The [privacy policy](../../PRIVACY.md) lists what each connected service receives.

## Coming from version 2

### What happens if my container updates by itself?

Version 3 starts with your version 2 Compose file and `.env` as they are, imports the settings on its first start and restarts once. It doesn't change your version 2 files. Please still make a copy of your folders first. The whole procedure, including the way back, is in [upgrade from version 2](deployment-profiles.md#upgrade-from-version-2).

### Why did my hearts or manual matches not come across?

Version 2 kept some of them only in Valkey, which the import doesn't read. [What comes across](deployment-profiles.md#what-comes-across) lists everything that does and doesn't.

### Where did SquidWTF go?

The service behind it is retired, so version 3 doesn't have it. Your own library plays as before, but if SquidWTF was your only service, your apps show no streaming songs until you choose another one in **Sources → Services**. If you don't have an account of your own, the setup guide's **Choose your sources** step offers the SpotiFLAC extension catalog.

### Why does a change in `.env` do nothing now?

Most settings moved to the dashboard, and a value saved there wins. `.env` is for the few things Allstarr needs before it starts, such as ports and folders. See [configuration](configuration.md).

### Which image tag do I want?

The one in the Compose file you downloaded, so you don't have to pick. The `beta` branch's Compose file names the newest version 3 beta. `:latest` and the default branch, `main`, are still version 2. [Install](deployment-profiles.md#install) lists the links.

## Everyday use

### Which apps work?

See [connect a music app](connect-apps.md), which also says how far each one has been checked.

### What do [A] and [E] mean?

**[A]** marks a song Allstarr added from a service, and **[E]** an explicit one. **[A]** doesn't stand for Apple Music. You can turn both off in your [Listening settings](../user-guide.md#listening-settings).

### Why does search in my app not show service songs?

Usually because the app searches its own offline copy of your library and never asks the server. See [search finds only my library](troubleshooting.md#search-finds-only-my-own-library).

### I hearted a song. Is it in my library now?

It's in your favorites, and by default Allstarr keeps a permanent copy of it. It isn't in your media server's music folder: that's a separate step, called **To library**. See [favorites and kept songs](../user-guide.md#favorites-and-kept-songs).

### Why does a big download take all day?

On purpose. Downloads that Allstarr saves take turns, so your service account doesn't get flagged. Playback never waits. The default pace and where to change it are in [favorites and kept songs](../user-guide.md#favorites-and-kept-songs).

### Are my plays scrobbled twice?

They can be, if your app or a Jellyfin plugin scrobbles to the same account as Allstarr. Pick one of them. Songs from your own library are only sent when your administrator turns that on; see [scrobbling](../user-guide.md#scrobbling).

### Can everyone in the house use their own accounts?

Yes. Everyone signs in with their own media-server account, and connects personal service accounts that nobody else can use. Administrators can also share one with the household.

## Running it

### Can I put it on the internet?

Put the music port behind HTTPS, and keep the dashboard private or behind a VPN. [HTTPS, private dashboard access and SSO](webui-access.md) has Caddy and nginx examples.

### Can I serve the dashboard under a path, like `/allstarr`?

Yes, with `ADMIN_BASE_PATH`. See [reverse-proxy path](webui-access.md#reverse-proxy-path).

### What should I back up?

The whole data folder, or at least the daily backups in it together with your kept music, which those backups don't include. See [backup and restore](storage.md).

### Does it run on a Raspberry Pi or another ARM machine?

The published image is built for 64-bit ARM as well as x86-64, so yes, on a 64-bit system. I'd give it a machine with room to spare if you want sound analysis, conversion or Apple downloads as well.

### Where do I ask for help?

Go through [troubleshooting](troubleshooting.md) first. For bugs, open an [issue](https://github.com/SoPat712/allstarr/issues); for questions, use [Discussions](https://github.com/SoPat712/allstarr/discussions). Please leave out passwords, tokens and private addresses, and send security problems [privately](../../SECURITY.md).
