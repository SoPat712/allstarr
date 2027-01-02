# HTTPS, private dashboard access and SSO

Out of the box, the dashboard on port 5275 only answers on the host's loopback address, and that's on purpose. URL prefixes and OpenID Connect (OIDC) sign-in are opt-in, so nothing on this page changes anything until you set it up. Music apps keep using port 5274 with their media-server accounts either way.

Password checks for the dashboard and Jellyfin sign-in, first setup and playlist re-authentication share two limits: 20 requests a minute from each client address, and 300 a minute across all of those together. The address that counts is the one left after your forwarded-header trust is applied. IPv6 addresses that share their first 64 bits count as one, since a single connection usually gets all of them. A request over the limit is turned away straight away, not queued, with HTTP 429 and a positive `Retry-After` value. OIDC completion callbacks and ordinary browsing, playback and seeking don't count against this sign-in budget.

Dashboard sign-in also counts wrong passwords for each username: after 10 within 15 minutes, that username gets the same HTTP 429 answer for the rest of the 15 minutes, whichever address it comes from. Music apps' own sign-in isn't counted here.

Every dashboard sign-in gets a fresh session, and the session the browser had before ends. The session cookie is `HttpOnly` and `SameSite=Strict` (`Lax` when the public address is private HTTP, so the identity provider's redirect still carries it), and `Secure` whenever the request came over HTTPS. Signing out deletes the session on the server, not just the cookie. Changes from the dashboard must come from the dashboard's own pages: the browser's `Sec-Fetch-Site` header is checked on every change (its `Origin` header on a plain HTTP address, where browsers leave the first one out), and the single sign-on and access settings also need the page's form token.

Dashboard sessions expire after 12 hours, or after 30 days when you choose **Keep me signed in** for media-server sign-in. Allstarr rechecks the media-server account whenever it validates a dashboard session, so disabling the account, revoking its backend credentials or changing its administrator role means a new sign-in. If the media server is down for a bit, protected requests return HTTP 503 and keep the existing session cookie. Just try again once the media server is back.

## Reverse-proxy path

For `https://media.example.org/allstarr/`, set:

```dotenv
ADMIN_BASE_PATH=/allstarr
```

Recreate the container after you change this value. A prefix can contain slash-separated letters, digits, hyphens or underscores. Leave the value empty to serve the dashboard at `/`.

Your proxy can either keep `/allstarr/` or strip it before forwarding to port 5275. Allstarr applies the configured prefix to assets, API requests, live updates, downloads and session cookies. It ignores `X-Forwarded-Prefix`, so a request can't choose its own mount point. If your proxy strips the prefix, redirect `/allstarr` to `/allstarr/` at the proxy.

An nginx location that strips the prefix looks like this:

```nginx
location = /allstarr { return 308 /allstarr/; }
location /allstarr/ {
    proxy_pass http://allstarr:5275/;
    proxy_set_header Host $host;
    proxy_set_header X-Forwarded-Host $host;
    proxy_set_header X-Forwarded-Proto $scheme;
    proxy_set_header X-Forwarded-For $remote_addr;
    proxy_buffering off;
    client_max_body_size 1g;
}
```

Heads up: this location doesn't add any authentication. Protect the whole path with your access proxy or private network, including API, asset and OIDC callback routes. Set the existing admin bind/allowlist policy for your proxy network; turning on a prefix doesn't open the listener. Only trust forwarded headers from your proxy, using `ForwardedHeaders__KnownProxies` or `ForwardedHeaders__KnownNetworks` in the container environment. Allstarr uses the trusted request scheme for secure session cookies.

Keep in mind that a path isn't a browser security boundary. Other applications on `media.example.org` share its origin and can make same-origin requests to Allstarr. My recommendation is a dedicated hostname when you can; otherwise, only share the hostname with applications you trust. Cookie paths and an access-proxy login don't remove this risk.

Admin responses include a `Content-Security-Policy` that runs scripts only from the dashboard itself (plus the page's own inline scripts, by hash), allows no plugins, sends forms only to the dashboard and forbids framing, together with `X-Frame-Options: DENY`, `X-Content-Type-Options: nosniff` and `Referrer-Policy: same-origin`. Open the dashboard in its own browser tab or window. A proxy that injects its own scripts into pages, such as a portal's toolbar or analytics, gets blocked by this policy. These protections cover pages, assets, redirects and API responses on the admin listener, and stay in place when you use a URL prefix. For remote access, set up HTTPS at the reverse proxy.

Allstarr limits request bodies itself: 30 MB unless a route sets its own limit. Uploads set larger ones: a backup file to restore up to 16 GiB (restoring a backup that is still on the server uploads nothing), an Apple Music package up to 512 MiB and listening-history files up to 500 MiB. nginx refuses bodies over 1 MB by default, which is why the dashboard location above sets `client_max_body_size 1g;`. Without it, those uploads fail at the proxy. A backup file over 1 GB needs a higher value there.

## Music clients over HTTPS

For remote music clients, I'd use a dedicated HTTPS hostname and forward it to the music listener. On a shared Docker network the upstream is `http://allstarr:8080`; from a proxy running on the Docker host it is normally `http://127.0.0.1:5274`. Keep port 5275 behind the administrator network or access proxy described above. Dashboard SSO doesn't replace music-client authentication.

Pass the complete request URI, query parameters, authorization headers, `Range` and `If-Range` through unchanged. Some clients authenticate downloads with nothing but an `api_key` query parameter. Turn off shared caching and response buffering for this upstream, and keep streaming responses and HTTP 206 headers intact. The [nginx proxy directives](https://nginx.org/en/docs/http/ngx_http_proxy_module.html) cover these controls. Set up WebSocket forwarding too if your client uses it.

Query strings can contain credentials, so your proxy's access logs must leave them out, along with authorization headers and cookies. The [default nginx access-log format](https://nginx.org/en/docs/http/ngx_http_log_module.html#log_format) includes the original request line, so use a sanitized format or turn off access logging for the music location. Allstarr's own redaction can't protect logs that another service writes.

Only trust forwarded addresses and schemes from the actual proxy, using the configured known proxies or networks. Don't trust arbitrary client-supplied forwarding headers. Keep **Install extensions from outside your home network** (Settings → Advanced) off unless you really need it; HTTPS doesn't require it.

Before you invite listeners, try sign-in, ordinary playback and a seek well into a track through the external HTTPS address. A dashboard page that loads fine doesn't prove that music-client requests or proxy range handling work. Protect the data directory and its backups together: the database, encryption key ring and browser data-protection keys form the recoverable installation.

URLs in extension diagnostics lose account details, query contents and fragments before new entries are stored. The log and activity APIs apply the same redaction when reading older entries. Static failure reasons and response statuses are still there.

### Caddy example

These examples put only the music listener on a public hostname. Run the proxy on the Docker host and keep the dashboard private. Swap the hostname for your own DNS name, point it at the proxy, and allow HTTPS through your firewall. For Caddy's usual certificate challenge, allow port 80 as well.

```caddyfile
music.example.org {
    reverse_proxy 127.0.0.1:5274 {
        flush_interval -1
    }
}
```

Caddy manages HTTPS certificates and forwards WebSockets on its own, which is neat. Leave access logging off for this site, or set up redaction before you turn it on. See the [Caddy reverse-proxy reference](https://caddyserver.com/docs/caddyfile/directives/reverse_proxy).

### nginx example

Put this inside nginx's `http` configuration, and supply a valid certificate and its private key with your certificate manager. The example redirects HTTP to HTTPS without copying the credential-bearing query into the redirect; configure clients with the HTTPS address from the start.

```nginx
map $http_upgrade $connection_upgrade {
    default upgrade;
    ''      close;
}

server {
    listen 80;
    server_name music.example.org;
    access_log off;
    return 308 https://music.example.org$uri;
}

server {
    listen 443 ssl;
    server_name music.example.org;
    ssl_certificate /etc/letsencrypt/live/music.example.org/fullchain.pem;
    ssl_certificate_key /etc/letsencrypt/live/music.example.org/privkey.pem;
    access_log off;

    location / {
        proxy_pass http://127.0.0.1:5274;
        proxy_http_version 1.1;
        proxy_set_header Host $host;
        proxy_set_header X-Forwarded-Host $host;
        proxy_set_header X-Forwarded-Proto $scheme;
        proxy_set_header X-Forwarded-For $remote_addr;
        proxy_set_header Upgrade $http_upgrade;
        proxy_set_header Connection $connection_upgrade;
        proxy_buffering off;
        proxy_request_buffering off;
        proxy_cache off;
        proxy_read_timeout 3600s;
    }
}
```

The upstream has no URI suffix, so the original path and query reach Allstarr. Range and authorization headers pass through by default. Review inherited error logging too: nginx error messages can contain the request URI. Protect and limit those logs, and please don't turn on debug logging with real accounts. See [nginx WebSocket forwarding](https://nginx.org/en/docs/http/websocket.html).

### Keep administration private

For a proxy on the Docker host, set these deployment values in `.env`. The music listener normally binds to all host interfaces; this override limits it to the local proxy. The dashboard values below are already the defaults.

```dotenv
PROXY_BIND_ADDRESS=127.0.0.1
ADMIN_BIND_ADDRESS=127.0.0.1
ADMIN_BIND_ANY_IP=false
```

Recreate Allstarr after you change deployment values. PLEASE don't forward ports 5274 or 5275 from the router; publish only the HTTPS proxy. Reach the dashboard locally or through an SSH tunnel to the host's loopback port. To allow direct LAN dashboard access instead, set `ADMIN_BIND_ADDRESS` to the host's LAN address, set `ADMIN_BIND_ANY_IP=true` and `ADMIN_TRUSTED_SUBNETS` to your actual LAN CIDR (for example `192.168.1.0/24`), and restrict port 5275 to that LAN in the host firewall. Don't add a public proxy route to port 5275.

If the proxy runs in Docker, attach it to Allstarr's private Docker network and use `allstarr:8080` for music. Host loopback addresses inside another container refer to that container itself. Keep the admin port unpublished outside the LAN.

Set `ForwardedHeaders__KnownProxies` in Allstarr's Compose `environment` to the exact address Allstarr sees for the proxy (often the Docker bridge gateway for a host proxy). Use `ForwardedHeaders__KnownNetworks` only for a dedicated, controlled proxy subnet. These are container environment settings, not automatically forwarded `.env` entries. Check the address for your own setup rather than trusting every private network. The edge proxy must overwrite incoming forwarding headers; the examples above do this. This preserves each client's sign-in budget and the original HTTPS scheme.

### Defaults to review before inviting listeners

| Setting | Shipped behavior |
| --- | --- |
| Dashboard binding | Host loopback by default; broader access requires explicit binding and trusted subnets. |
| Dashboard session lifetime | 12 hours; **Keep me signed in** uses 30 days. Single sign-on uses 12 hours. These lifetimes are fixed, not dashboard settings. |
| Sign-in limits | 20 requests per minute per client address (per /64 for IPv6) and 300 globally across protected sign-in actions, plus 10 wrong dashboard passwords per username in 15 minutes; HTTP 429 includes `Retry-After`. These limits are fixed. |
| Password sign-in for the dashboard | On. You can leave only single sign-on once SSO works for you; `ADMIN_PASSWORD_SIGN_IN=true` turns passwords back on. |
| Install extensions from outside your home network | Off by default (Settings → Advanced). Keep it off; HTTPS music access does not need it. |
| Music-client address | Set **Settings → Apps → Music-client address** to the HTTPS hostname. Each listener's settings show it. This changes what people copy, not the listener binding. |

Validate with `caddy validate --config /etc/caddy/Caddyfile` or `nginx -t` before reloading your proxy. Then use an outside-LAN connection to check music-client sign-in, provider playback and a far seek, and confirm the dashboard is unreachable there. Allstarr exposes one selected music protocol per deployment; test the protocol your installation uses. To be clear, these examples don't set up DNS, certificates, firewall rules or an existing proxy for you.

## OIDC login

Register a confidential web client with your identity provider. Turn on authorization-code flow with PKCE, and register this exact redirect URI:

```text
https://media.example.org/allstarr/api/admin/auth/oidc/callback
```

Keep `ADMIN_BASE_PATH=/allstarr` in `.env` if you use that prefix. Set up single sign-on in the **Single sign-on** card in **Settings → People and sign-in**. Turn on **Sign in with your identity provider**, then enter **Issuer address** `https://identity.example.org`, **Client ID** `allstarr`, **Public Allstarr address** `https://media.example.org/allstarr` and your own **Client secret**. The card shows the redirect URI to register, with a **Copy** button. Set **Sign-in button name** to the name you want on the sign-in page; it defaults to "Single sign-on". Saving restarts Allstarr. The settings and the encrypted client secret are saved in the data folder.

Use your provider's issuer URL, which may include a realm or application path. Both addresses need HTTPS, except that HTTP is allowed for private or local addresses: private IP ranges, `localhost`, and names ending in `.local`, `.lan`, `.internal` or `.home.arpa`. The public address must end at the configured base path, with no query or fragment. For a dedicated hostname with no prefix, leave `ADMIN_BASE_PATH` empty and use `https://allstarr.example.org` as the public URL.

Client secrets are encrypted for the exact identity service and client ID and are never shown again. Keep the data-protection keys and encryption key ring across restarts. Changing the issuer or client ID needs a new secret. If saved encryption keys are missing, single sign-on stays off for review while media-server sign-in keeps working. Old single sign-on values from a version 2 `.env` are shown for review in the import preview, never turned on automatically.

### Link a media-server account

1. On the sign-in page, choose **Continue with** followed by your sign-in button name, for example **Continue with Home SSO** if you named it "Home SSO".
2. Sign in at the identity provider.
3. Enter your Jellyfin or Subsonic credentials and choose **Link account and sign in**.

Allstarr binds the verified issuer and subject to that exact backend account. Email addresses and IdP role claims don't choose a media account or grant administrator access. One SSO identity links to one media-server account, and a media-server account has one SSO link. Disconnect an existing link before choosing another account.

For Jellyfin, Allstarr stores the linked account's access token encrypted. For Subsonic, it stores the supplied media-server credential encrypted; the linking screen explains this before submission. Ordinary Subsonic login doesn't keep that credential. On future SSO logins, Allstarr checks the stored credential with the selected media server and reads its current permissions. A changed backend URL, rejected credential, or disabled account prevents SSO login.

Linking ends in the same kind of session as an SSO sign-in, even though you typed your media-server password to do it. SSO creates a normal 12-hour Allstarr session; **Keep me signed in** doesn't apply to it. Signing out ends the local session, not the identity-provider session. If the identity provider is down, media-server username and password sign-in still works, unless you turned it off (see below).

Allstarr checks the identity provider's answer before it trusts it: the state and nonce have to match this browser's sign-in, the code exchange uses PKCE, and the ID token's signature, issuer and audience must be right. A token that names another client as its authorized party, or lists several audiences without naming Allstarr as the one it's for, is refused, and each answer works only once. Any failure, including an error from the identity provider, sends you back to the sign-in page with "SSO sign-in failed" and nothing else from the answer. Allstarr only ever returns you to the **Public Allstarr address**; a link can't send you anywhere else after sign-in.

### Only allow single sign-on

Once SSO works for you, you can turn password sign-in off for the dashboard. It's the **Sign in with media-server password** switch in the **Signing in** card under **Settings → People and sign-in**. Your music apps aren't affected: they keep signing in with their media-server accounts as before.

Allstarr only lets you turn it off when single sign-on is set up and running, your own account is linked, and you signed in with SSO for this session. That way you know SSO actually works for you before passwords stop. Turning it off signs out everyone who signed in with a password, straight away. After that:

- The sign-in page only shows the **Continue with** button.
- A password sent to the dashboard's sign-in is refused, the same way for every username and password, without asking the media server.
- Someone whose SSO identity isn't linked yet still links it the usual way: they come back from the identity provider, then enter their media-server password once. That password only works inside this link step, and what they get is an SSO session.
- **Disconnect** is refused, since SSO is everyone's only way in. Turn password sign-in back on first.

If single sign-on stops running, because you turned it off or its saved keys went missing, password sign-in comes back on its own.

If your identity provider breaks while password sign-in is off, add this line to the `.env` beside your Compose file (or `ADMIN_PASSWORD_SIGN_IN: "true"` under `environment:` in a Compose override) and recreate the container with `docker compose up -d`:

```dotenv
ADMIN_PASSWORD_SIGN_IN=true
```

Passwords work again after the restart, whatever the switch says. Once SSO works again, remove the line and recreate the container so the switch decides again. `ADMIN_PASSWORD_SIGN_IN=false` keeps passwords off the same way, but only while SSO is running. The one-time dashboard access code from the container log is a different thing: it only lets one browser past the network check to the sign-in page, and never signs anyone in, so it doesn't get around SSO-only sign-in either.

### Disconnect and recover

To remove your link and revoke its stored credential, open **Settings → People and sign-in** (listeners: **Settings → Listening**), find your link in the **Signing in** card and choose **Disconnect…**, then confirm. Existing SSO-created Allstarr sessions stop working, so if you signed in with SSO you're signed out; a session from media-server sign-in remains usable. While password sign-in is off, Allstarr refuses to disconnect anyone, since SSO is their only way in. If the stored credential expires, start SSO again and authenticate the same media account to renew the link.

Turning off single sign-on in Settings → People and sign-in restarts Allstarr and ends existing SSO sessions, without changing music-app sign-in. A backup preserves account links, encrypted credentials and the browser session protection keys. Backups from earlier versions, and the ones Allstarr saves before an update, don't have those protection keys, so you'll need to sign in again after restoring one onto a fresh installation. A stopped copy of the complete data folder always has them.

If callbacks fail, check the exact redirect URI, public URL, proxy path handling and trusted forwarded-protocol configuration. Please don't include authorization codes, cookies, passwords or tokens in bug reports.
