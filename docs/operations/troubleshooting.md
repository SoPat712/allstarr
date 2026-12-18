# Troubleshooting

Problems people meet on a first run, and what to check. Problems during an upgrade from version 2 are under [if something goes wrong](deployment-profiles.md#if-something-goes-wrong).

Start with the container log and status, in the folder with your Compose file:

```bash
docker compose ps
docker compose logs --tail 200 allstarr
```

`./allstarr.sh status` and `./allstarr.sh logs allstarr` do the same. Read a log before you share it, and remove addresses you want to keep private.

## Docker can't start Allstarr

- **A port is already in use.** Another service holds port 5274 or 5275 on the host. Set `PROXY_PORT` or `ADMIN_PORT` in `.env` to a free port, then run `docker compose up -d`.
- **Allstarr asks for a persistent folder or says the data folder is not ready.** The data folder must be mounted at `/app/data` and sit on local disk; Allstarr refuses a database on NFS or SMB. See [the data folder](storage.md#the-data-folder).
- **A change in `.env` did nothing.** Deployment values are read when the container is created. Run `docker compose up -d` or `./allstarr.sh up`; `docker compose restart` keeps the old values.

## Setup can't reach the media server

Setup says **Media-server verification timed out** or **Media-server verification or storage is unavailable**. Allstarr uses the address from inside its container, not from your browser:

- `localhost` and `127.0.0.1` inside the container mean Allstarr itself.
- For a media server on the same host, use `http://host.docker.internal:8096` for Jellyfin or `http://host.docker.internal:4533` for Navidrome. The Compose file points that name at the host. The media server must listen on an address Docker's network can reach, not only on the host's `127.0.0.1`.
- For a media server in another container, use the host's address and the port it publishes, or put both containers on a shared Docker network and use the media server's container name, such as `http://jellyfin:8096`.
- For a media server on another machine, use the address your music apps use for it.
- Include the base path if your media server has one, such as `http://host.docker.internal:8096/jellyfin`.

To test an address, run it from inside the container:

```bash
docker compose exec allstarr curl -sS -o /dev/null -w '%{http_code}\n' http://host.docker.internal:8096
```

Any HTTP status means Allstarr reaches the server. A connection error or timeout means it doesn't.

**The media server did not verify an active administrator** means the address answered but the sign-in failed or the account is not a media-server administrator. Check the username and password, and that the address goes to the media server itself, not to a login page in front of it.

## The dashboard doesn't open

The dashboard listens only on the host's loopback address unless you change it.

- **On the machine that runs Docker,** open `http://localhost:5275`.
- **From another computer,** nothing answers on port 5275 by default. Open an SSH tunnel, then browse to `http://localhost:5275` on your own computer:

  ```bash
  ssh -L 5275:127.0.0.1:5275 you@your-server
  ```

  To open the dashboard to your network instead, follow [keep administration private](webui-access.md#keep-administration-private).
- **A page says the dashboard is not open to this computer.** It names the address your request came from and the two lines to set in `.env`: `ADMIN_BIND_ANY_IP=true` and that address's network in `ADMIN_TRUSTED_SUBNETS`. Set them, then run `docker compose up -d`. On an installation upgraded from version 2, the page also offers a one-time access code for that browser alone; see [the dashboard doesn't open](deployment-profiles.md#if-something-goes-wrong). A request from Docker's own network is the usual case on the computer that runs Docker, and for every computer on Docker Desktop, Synology and rootless Docker; allowing that network allows everyone who can reach port 5275, so limit the port in your firewall.
- **Behind a reverse proxy at a path,** set `ADMIN_BASE_PATH`. See [reverse-proxy path](webui-access.md#reverse-proxy-path).

## Music apps can't connect or sign in

- Apps connect to port 5274, not the dashboard's 5275. Choose the server type this Allstarr fronts in the app: Jellyfin for a Jellyfin server, Subsonic or OpenSubsonic for a Subsonic server.
- Check the port from the app's network: `curl http://<allstarr-host>:5274/health` gets an answer when it is reachable. If not, check the host firewall and `PROXY_BIND_ADDRESS`.
- Sign in with your usual media-server username and password. Music apps work once setup has saved the media-server connection and Allstarr has restarted. Before that, port 5274 answers every app request with "Allstarr isn't set up yet. Finish setup in its dashboard." (a Jellyfin app gets HTTP 503, a Subsonic app a failed answer with error 0), or, during the restart, with a message to try again in a minute.
- After many failed sign-ins in a minute, Allstarr answers `429` for a short while. Wait a minute and try again.
- The address listeners copy comes from **Settings → Apps → Music-client address**. For apps outside your home, see [music clients over HTTPS](webui-access.md#music-clients-over-https).

[Client compatibility](client-compatibility.md) lists known limits of each app.

## Your own songs don't show in playlists and matches

Music apps browse your library straight from the media server, so browsing works at once. Matching playlist songs to your own files, mixes and adding to the library use Allstarr's index of your library.

- While the index is empty, as on a new installation, it starts at once; otherwise it waits about three minutes after a start. It refreshes every 15 minutes, and a sign-in asks for a refresh straight away, so the administrator's first sign-in after setup is indexed at once. Once songs are indexed, sign-ins close together share at most one refresh a minute. It covers each person from their first sign-in. A large library takes a while to read the first time.
- Administrators see how many songs are indexed on Home's **Library** card. **Activity → Jobs** shows **Refresh library index** runs and any failure.
- On Jellyfin, the index needs saved media-server access. Leave **Let Allstarr tell Jellyfin when it adds songs** on during setup (the default), or turn on **Allow playlist sync and library scans** in the **Media server** card of **Settings → People and sign-in**.
- On Subsonic, the index needs one listener to allow it: **Allow Subsonic access** in the setup form or at sign-in, or the same button in **Sources → My accounts**. Until then Home and the setup guide say the library isn't indexed yet.

## Still stuck

Listeners can send a problem to their administrator from **Report a problem** in the dashboard. For a bug in Allstarr itself, open an issue with the repository's bug report template. Leave out passwords, tokens, cookies, signed links and private addresses.
