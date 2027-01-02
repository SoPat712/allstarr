# Troubleshooting

These are the problems people usually run into, and what I'd check for each. The first ones are about getting started. For general questions there's the [FAQ](faq.md). If you're upgrading from version 2, look under [if something goes wrong](deployment-profiles.md#if-something-goes-wrong) instead.

Whatever the problem, start with the container log and status. Run these in the folder with your Compose file:

```bash
docker compose ps
docker compose logs --tail 200 allstarr
```

Please read a log before you share it, and take out any addresses you want to keep private.

## Docker can't start Allstarr

- **A port is already in use.** Another service holds port 5274 or 5275 on the host. Set `PROXY_PORT` or `ADMIN_PORT` in `.env` to a free port, then run `docker compose up -d`.
- **Allstarr asks for a persistent folder or says the data folder is not ready.** The data folder must be mounted at `/app/data` and sit on local disk; Allstarr won't put its database on NFS, SMB or a Windows drive like `C:`. See [the data folder](storage.md#the-data-folder).
- **A change in `.env` did nothing.** Deployment values are read when the container is created. Run `docker compose up -d`; `docker compose restart` keeps the old values, so it won't help here.
- **An image can't be downloaded.** Compose needs both of its images before it starts anything. When it can't download `allstarr-session-verifier`, it builds that one from the repository instead, which takes a few minutes. If that fails too, `docker compose up -d allstarr` starts Allstarr without the sign-in helper, and `docker compose up -d` adds it later.
- **An update changed nothing.** Look for an `ALLSTARR_IMAGE` line in `.env`. It keeps Allstarr on that version, whatever the Compose file says. Remove it, then run `docker compose up -d`.

## Setup can't reach the media server

Setup says **Media-server verification timed out** or **Media-server verification or storage is unavailable**. Remember that Allstarr reaches the address from inside its container, not from your browser:

- `localhost` and `127.0.0.1` inside the container mean Allstarr itself.
- For a media server on the same host, use `http://host.docker.internal:8096` for Jellyfin or `http://host.docker.internal:4533` for Navidrome. The Compose file points that name at the host. The media server must listen on an address Docker's network can reach, not only on the host's `127.0.0.1`.
- For a media server in another container, use the host's address and the port it publishes, or put both containers on a shared Docker network and use the media server's container name, such as `http://jellyfin:8096`.
- For a media server on another machine, use the address your music apps use for it.
- Include the base path if your media server has one, such as `http://host.docker.internal:8096/jellyfin`.

To test an address, try it from inside the container:

```bash
docker compose exec allstarr curl -sS -o /dev/null -w '%{http_code}\n' http://host.docker.internal:8096
```

Any HTTP status means Allstarr can reach the server. A connection error or a timeout means it can't.

**The media server did not verify an active administrator** means the address answered, but the sign-in failed or the account isn't a media-server administrator. Double-check the username and password, and make sure the address goes to the media server itself, not to a login page in front of it.

## The dashboard doesn't open

Unless you change it, the dashboard only listens on the host's loopback address. That's on purpose!

- **On the machine that runs Docker,** open `http://localhost:5275`.
- **From another computer,** nothing answers on port 5275 by default. Open an SSH tunnel, then browse to `http://localhost:5275` on your own computer:

  ```bash
  ssh -L 5275:127.0.0.1:5275 you@your-server
  ```

  To open the dashboard to your network instead, follow [keep administration private](webui-access.md#keep-administration-private).
- **A page says the dashboard is not open to this computer.** It names the address your request came from and the two lines to set in `.env`: `ADMIN_BIND_ANY_IP=true` and that address's network in `ADMIN_TRUSTED_SUBNETS`. Set them, then run `docker compose up -d`. On an installation upgraded from version 2, the page also offers a one-time access code for that browser alone; see [the dashboard doesn't open](deployment-profiles.md#if-something-goes-wrong). A request from Docker's own network is the usual case on the computer that runs Docker, and for every computer on Docker Desktop, Synology and rootless Docker; allowing that network allows everyone who can reach port 5275, so please limit the port in your firewall.
- **Behind a reverse proxy at a path,** set `ADMIN_BASE_PATH`. See [reverse-proxy path](webui-access.md#reverse-proxy-path).

## Music apps can't connect or sign in

- Apps connect to port 5274, not the dashboard's 5275. In the app, choose the server type this Allstarr fronts: Jellyfin for a Jellyfin server, Subsonic or OpenSubsonic for a Subsonic server.
- Check the port from the app's network: `curl http://<allstarr-host>:5274/health` gets an answer when it's reachable. If it doesn't, check the host firewall and `PROXY_BIND_ADDRESS`.
- Sign in with your usual media-server username and password. Music apps work once setup has saved the media-server connection and Allstarr has restarted. Before that, port 5274 answers every app request with "Allstarr isn't set up yet. Finish setup in its dashboard." (a Jellyfin app gets HTTP 503, a Subsonic app a failed answer with error 0), or, during the restart, with a message to try again in a minute.
- After more than 20 sign-ins from one address within a minute, or 300 in total, Allstarr answers `429`. This counts the dashboard and Jellyfin apps, and sign-ins that worked too. Wait a minute and try again.
- The address listeners copy comes from **Settings → Apps → Music-client address**. For apps outside your home, see [music clients over HTTPS](webui-access.md#music-clients-over-https).
- The browser shows nothing useful on port 5274. That's the music port: the dashboard is on 5275. Before setup is finished, the page there tells you where the dashboard is.

[Connect a music app](connect-apps.md) has the steps for each app, and [client compatibility](client-compatibility.md) lists the limits I know of.

## A web app reports a network error

This one is for music apps that are built like a browser: Feishin's web version and its Docker image, and Feishin on the desktop too. Sign-in fails with something like "A network error occurred", while a phone app signs in fine. A browser refuses to let one website call another unless the server allows it.

Allstarr lets any web app connect, just as Jellyfin and Navidrome do, so this normally works by itself. You only need to list the app's address when somebody already filled in **Websites that may use the API**, because then only the addresses on that list are allowed.

In Feishin with a Subsonic server, also check the server type you picked: it has to be **OpenSubsonic**. See [Feishin](connect-apps.md#feishin).

1. In the dashboard, open **Settings → Apps → Websites that may use the API**.
2. Enter the web app's address exactly as your browser shows it: scheme, host and port, with nothing after it, for example `http://192.0.2.10:9180`. Separate several with commas.
3. Save it. This setting restarts Allstarr, so give it a moment, then reload the web app.

If it still fails, look at the two addresses. A web app opened over HTTPS can only call Allstarr over HTTPS too, whatever Allstarr allows.

## Remote control and "Play to" don't work

Controlling one device from another uses a WebSocket, a connection that stays open. If playback works but the other device never shows up, or commands do nothing:

- Point both apps at Allstarr's music address. A device that's signed in to the media server directly is in a different place.
- Behind a reverse proxy, turn on WebSocket forwarding for the music address. Caddy does it by itself; the [nginx example](webui-access.md#nginx-example) has the lines nginx needs.
- Remember that SyncPlay isn't available through Allstarr.

## Search finds only my own library

- **Check that a service is ready.** In **Sources → Services**, at least one service that can search needs **Use this source** set to **On**, and shouldn't say **Sign in needed** or **Not working**. Services set to **Off** don't take part.
- **Check how the app searches.** Some apps search a copy of your library they synced earlier and never ask the server. Turn off the app's offline mode, or use its online search if it has one.
- **Check the filters.** **Clean only** in your [Listening settings](../user-guide.md#listening-settings) hides songs that aren't known to be clean.
- Search inside Jellyfin itself doesn't go through Allstarr, so it never shows service songs.

## Plays don't show up on Last.fm or ListenBrainz

- Songs from your own library are only sent when **Scrobble songs from your own library** is on in **Settings → History and scrobbling**. It's off by default, since many media servers send those themselves.
- The account has to belong to you, or be shared with you. See [connect a destination](scrobbling.md#connect-a-destination).
- Listens that are waiting or failed are listed at the top of **Sources → My accounts**, with what to do next. [Repair waiting listens](scrobbling.md#repair-waiting-listens) explains the choices.

## A song or album isn't added to the library

Open it in **Library → To library**. Each song says which step it's on, or why it stopped.

- **Waiting its turn on a paced account.** Downloads take turns on each service account and have a daily limit, on purpose. The song says when it starts. See [favorites and kept songs](../user-guide.md#favorites-and-kept-songs).
- **Needs a look.** Allstarr won't decide this one for you: no connected service had the song at the quality your profile accepts, or the file didn't pass its quality check. An administrator can **Try the next source** when there is one, or **Skip this song**. The lowest quality is under **Quality of added songs** in **Settings → Library**.
- **There's no folder to choose.** Allstarr has to be able to write to the music folder from inside its container. See [adding to your library](../user-guide.md#adding-to-your-library). Folders are found through Jellyfin; a Subsonic server doesn't offer them.
- **"The library song or its listener handover was not confirmed after ten minutes."** The file is in place, but Jellyfin hasn't shown it yet. That's usually a slow scan, a network share, or a Jellyfin library that points at a different folder. Look for the song in Jellyfin first. Once it shows, choose **Try again** on the addition; it carries on where it stopped.
- **It has been measuring loudness for ages.** ReplayGain reads every song completely, so long albums on a small machine take a while. You can turn it off under **Tags and extras** in the same settings.

## Your own songs don't show in playlists and matches

Music apps browse your library straight from the media server, so browsing works right away. Matching playlist songs to your own files, mixes and adding to the library use Allstarr's own index of your library instead.

- While the index is empty, as on a new installation, it starts at once; otherwise it waits about three minutes after a start. It refreshes every 15 minutes, and a sign-in asks for a refresh straight away, so the administrator's first sign-in after setup is indexed at once. Once songs are indexed, sign-ins close together share at most one refresh a minute. It covers each person from their first sign-in. A big library takes a while to read the first time, so give it a bit.
- Administrators see how many songs are indexed on Home's **Library** card. **Activity → Jobs** shows **Refresh library index** runs and any failure.
- On Jellyfin, the index needs saved media-server access. Leave **Let Allstarr tell Jellyfin when it adds songs** on during setup (the default), or turn on **Allow playlist sync and library scans** in the **Media server** card of **Settings → People and sign-in**.
- On Subsonic, the index needs one listener to allow it: **Allow Subsonic access** in the setup form or at sign-in, or the same button in **Sources → My accounts**. Until then Home and the setup guide say the library isn't indexed yet.

## Still stuck

Listeners can send a problem to their administrator from **Report a problem** in the dashboard. If you think you've found a bug in Allstarr itself, please open an issue with the repository's bug report template. Leave out passwords, tokens, cookies, signed links and private addresses!
