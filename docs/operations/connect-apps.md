# Connect a music app

You only need three things: Allstarr's address, your media-server username and your media-server password. **Connect a music app** in your [Listening settings](../user-guide.md#connect-your-music-app) shows the first two, each with a **Copy** button.

- **Address:** Allstarr's music port, for example `http://192.0.2.10:5274`, or the HTTPS address your administrator set up. Port 5275 is the dashboard, and music apps can't use it.
- **Server type:** the kind of server your Allstarr sits in front of. If your household runs Jellyfin, choose Jellyfin in the app. If it runs Navidrome or another Subsonic server, choose Subsonic, OpenSubsonic or Navidrome. One Allstarr speaks one of the two, never both.
- **Sign-in:** the username and password you already use on the media server. Don't use a service password, or a Jellyfin API key.

If the app already knows your media server, add Allstarr as a second server instead of editing the first one. Then you can always switch back and compare.

## Which apps have been tried

I'd rather tell you exactly how far each app has been checked than put a tick next to everything:

- **Used for real** means the app itself was run against Allstarr.
- **Requests tested** means the automated tests replay requests taken from the app's source code, but nobody has written down a full run of the app itself.
- **Not checked** means it should work because it speaks the same protocol, and that's all I can promise.

| App | Runs on | Jellyfin | Subsonic / OpenSubsonic |
| --- | --- | --- | --- |
| [Feishin](https://github.com/jeffvli/feishin) | Desktop | Used for real | Requests tested |
| [Finer Player](https://monk-studio.com/finer) | iPhone | Used for real | — |
| [Musiver](https://music.aqzscn.cn/en/) | Mobile | Used for real | — |
| [Finamp](https://github.com/finamp-app/finamp) | Android and iOS | Requests tested | — |
| [Jellyfin Web](https://github.com/jellyfin/jellyfin-web) | Web browser | Used for real | — |
| [Tempo](https://github.com/CappielloAntonio/tempo) | Android | — | Requests tested |
| [Symfonium](https://symfonium.app/) | Android, paid after a trial | Not checked | Not checked |

None of this is a promise for every version of an app: apps change, and so does Allstarr. Any other music app for Jellyfin or Subsonic is worth a try too. If you use one, working or not, I'd love to [hear how it went](client-compatibility.md#reporting-a-client-problem).

## Feishin

Open **Manage servers**, add a server and choose **Jellyfin**, or the Subsonic type if that's what your household runs. Enter the address, your username and your password.

That's all it needs. With a Subsonic server, Feishin's web version also needs its own address on a list; see [a web app reports a network error](troubleshooting.md#a-web-app-reports-a-network-error).

## Finer Player and Musiver

Add a Jellyfin server with the address, then sign in. Your imported playlists and mixes are under Playlists.

## Finamp

Add a Jellyfin server with the address, sign in, then choose your music library. Finamp can also work from what it has downloaded; in its offline mode, it only shows downloads.

## Jellyfin Web

Choose **Open web player** on the **Connect a music app** card, or open the music address in your browser, for example `http://192.0.2.10:5274`. Sign in and open your music library. Films, shows and the Jellyfin dashboard aren't available through Allstarr, so keep using Jellyfin's own address for those.

## Tempo

Add a Subsonic server with the address, sign in, then refresh your library.

## Symfonium

Add a Jellyfin or Subsonic / OpenSubsonic media provider, enter the address, your username and your password, then sync the provider. Symfonium's own pages cover [Jellyfin](https://docs.symfonium.app/wiki/providers/jellyfin-media-provider-configuration/) and [Subsonic](https://docs.symfonium.app/wiki/providers/subsonic-opensubsonic-media-provider-configuration/).

Apps that sync a copy of your library to the phone search that copy. Service songs don't show up there, only where the app asks the server.

## Any other app

Pick the server type, enter the address and sign in. If the app wants a host and a port in separate fields, the port is `5274` (or `443` behind HTTPS). If it asks for a path, leave it empty.

[Music Assistant](music-assistant.md) has its own page.

## Try it out

For your first listen, I'd suggest going through the basics:

1. Play a song from your own library, then seek ahead.
2. Search for a song you don't own. If a service that can play it is connected, it shows up marked **[A]**.
3. Heart a song, and add one to a playlist.
4. Download something and play it with the device offline.

A download or offline cache belongs to that app, not to Allstarr, so please check that it really plays offline before you travel!

If something fails, try the same thing against your media server's own address. When it fails there too, the problem isn't in Allstarr. Otherwise, start with [troubleshooting](troubleshooting.md#music-apps-cant-connect-or-sign-in). What each kind of app can and can't show is in [client compatibility](client-compatibility.md).
