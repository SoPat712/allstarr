# Client API

The Allstarr client API gives music apps access to tracks, lyrics, playback,
matches and listener state. It runs on the music listener, normally port `5274`,
with a Jellyfin backend. Subsonic deployments use the Subsonic compatibility
surface instead.

The client API is off by default. An administrator turns it on in the dashboard
under Settings → Apps → **Apps built for Allstarr**. While it is off, client API
requests return `404`.

The [API guide](v1.md) describes every route under `/allstarr/v1`: a shared track
shape, optional views, batched reads and signed playback links. [Worked examples](examples.md) walks
through a whole app session with real-looking requests and answers.

Endpoints are resources, not screens. Your app combines resources to build its
interface. Use the batch resource when you want several ordinary reads at once.

Existing Jellyfin and Subsonic apps don't need to implement this API; they keep
using their normal protocol through Allstarr. See [client compatibility](../operations/client-compatibility.md).

## Authentication

Use the listener's Jellyfin access token. A server API key or dashboard cookie
does not establish a listener. Allstarr verifies the token with Jellyfin and
applies that listener's library access, source accounts and preferences.

Send `Authorization: Bearer <token>`. Jellyfin's own `X-Emby-Token: <token>` and
`Authorization: MediaBrowser ... Token="<token>"` headers are accepted too.
Never put the listener token in a URL: query credentials return `401`.
The event stream and ping read the token only from the `Authorization`
header, as either `Bearer <token>` or the MediaBrowser `Token="<token>"` form;
`X-Emby-Token` alone returns `401` there.

Examples use `BASE=http://localhost:5274` and an `ALLSTARR_TOKEN` environment
variable containing your listener token. Use HTTPS when connecting remotely.

```bash
BASE=http://localhost:5274
curl -H "Authorization: Bearer $ALLSTARR_TOKEN" "$BASE/allstarr/v1/tracks/$TRACK_ID"
```

The signed stream URL returned by playback resolution is a separate, expiring
media credential. A player can use it without sending the Jellyfin token. Keep
signed URLs private. Returned public artwork URLs can also be loaded without a token.

## Specification and versions

The checked-in OpenAPI file is
[client-v1.json](../../apis/specifications/allstarr/client-v1.json). It defines
the routes, parameters and JSON schemas covered by the guide. A running
Jellyfin deployment also serves it at `/allstarr/v1/openapi.json` while the
client API is enabled.

The path selects the API version. The application version is separate.
The session `features` map reports available features; check it before showing
optional controls. Don't infer feature availability from the server version.
Treat IDs and continuation cursors as opaque. Preserve unknown response fields
and tolerate additional fields when reading JSON.

This API used to live at `/allstarr/v2`. Those paths, including paths inside a
batch, still answer the same way for now, so apps people already installed keep
working; new and updated apps use `/allstarr/v1`. The older API that used `/allstarr/v1`
before it (capabilities, `items/…` and its other routes) has been removed; the
[API guide](v1.md#earlier-versions) lists where each of its routes went.

## Errors

Ordinary failures return JSON with `code` and `error`. Use the HTTP status and
code for behavior; display the short error text as needed.

| Status | Code | Meaning |
| --- | --- | --- |
| 400 | `invalid_request` | Invalid parameters, names or request body. |
| 401 | `unauthorized` | Missing or rejected listener credentials. |
| 403 | `forbidden` | No available listener or insufficient permission. |
| 404 | `not_found` | Unknown, hidden, disabled or unavailable resource. |
| 409 | `conflict` | State changed; refresh before saving again. |
| 416 | `range_not_satisfiable` | Requested byte or time range cannot be served. |
| 503 | `unavailable` | Temporary upstream or local capacity failure. |

Some operations return a more specific code in the same shape:

| Status | Code | From |
| --- | --- | --- |
| 400 | `no_source`, `source_off`, `account_required`, `playlist_required`, `album_not_supported`, `playlist_read_unavailable`, `source_unavailable` | [Importing a playlist link](v1.md#post-allstarrv1meplaylistsimport) |
| 400 | `playlist_file_empty`, `playlist_file_unsupported`, `playlist_file_too_large` | [Importing a playlist file](v1.md#post-allstarrv1meplaylistsfiles) |
| 403 | `household_fix` | [Removing an artist link](v1.md#delete-allstarrv1artistslibraryartistidlinksserviceartistid) that was set for the household |
| 409 | `source_unavailable` | Importing a playlist link its source can't read right now |
| 409 | `playlist_not_synced` | [Exporting a playlist](v1.md#get-allstarrv1meplaylistsidexport) before its first sync |

Handle a code you don't know by its status. Media and
already-started event streams have their own response types; do not assume every
response is JSON. A `304` has no body and means the client's stored representation is current.

## Limits and retries

There's no general requests-per-minute quota on ordinary client API reads.
Provider limits and local capacity still apply. Honor `Retry-After` when present,
use bounded backoff for temporary failures, and stop retrying rejected credentials.

- A track list accepts at most 100 IDs. A batch accepts 1–20 reads.
- The event stream allows eight connections per listener and 256 in total.
  A listener's ninth connection ends their oldest one; past 256 a connection
  returns `503`. Reuse a connection.
- Provider audio defaults to six concurrent streams per listener. Local media
  conversion defaults to two concurrent jobs. Administrators can change these
  limits; capacity failures return `503` with `Retry-After`.
- Password sign-in has a separate budget of 20 requests per minute per client
  address and 60 globally, returning `429`. It does not count ordinary token
  reads, playback or seeks. See [dashboard access](../operations/webui-access.md).
