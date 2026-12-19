# Music Assistant

[Music Assistant](https://www.music-assistant.io/) works through Allstarr with either of its music providers: the Jellyfin provider on a Jellyfin deployment, or the OpenSubsonic provider on a Subsonic deployment. It sees your library the way any other app does, through Allstarr's music-client address, so service songs found in search and Allstarr's playlists and mixes added to apps reach your speakers too.

## Connect it

Use the same music-client address your other apps already use (set in the dashboard under **Settings → Apps → Music-client address**), not the address of the media server behind Allstarr.

**Jellyfin deployment.** In Music Assistant, add the **Jellyfin** music provider:

1. **Server**: the music-client address, for example `http://192.0.2.10:5274` with the default port, `http://allstarr:8080` when Music Assistant runs in the same Compose project, or `https://music.example.com` through a reverse proxy.
2. **Username** and **Password**: your Jellyfin account. Allstarr checks them with Jellyfin, just as it does for other apps.
3. Choose the music libraries to sync.

**Subsonic deployment.** Add the **OpenSubsonic** music provider:

1. **Base URL** and **Port**: the music-client address and its port.
2. **Username** and **Password**, or an **API key** when your media server offers OpenSubsonic API keys. Allstarr asks the media server whose key it is and does not save the key.
3. Leave **Path** empty unless a reverse proxy serves Allstarr below a sub-path.

## What it uses

Music Assistant reads the library page by page, looks up single artists, albums, songs and playlists, searches, plays songs, shows artwork and lyrics, and can heart songs and edit playlists. Allstarr's automated tests replay the requests both providers send, so a change that drops a field Music Assistant depends on fails before release.

A few limits to know about:

- Music Assistant does not send playback reports to the server, so songs played through it are not scrobbled or counted in listening history by Allstarr. If you want those plays recorded, I'd use Music Assistant's own scrobbling.
- Its Jellyfin provider hearts songs only; album and artist favorites stay in Music Assistant.
- On a Subsonic deployment it asks for top songs by artist name, so an artist that shares a name with another may show that artist's top songs too.

If something doesn't work, please see [reporting a client problem](client-compatibility.md#reporting-a-client-problem).
