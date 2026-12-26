# Client API worked examples

One app session from start to finish: sign in, look around, search, play a song and report it. Every rule behind these calls is in the [API guide](v1.md) and the [API overview](README.md). The names, ids and addresses are made up. An automated test checks each answer here against the [OpenAPI file](../../apis/specifications/allstarr/client-v1.json), so the shapes are the real ones; lists are cut short.

## 1. Sign in

Allstarr has no sign-in of its own. Sign in to Jellyfin through Allstarr's address, the way any Jellyfin app does, and keep the `AccessToken` it answers with:

```bash
BASE=https://music.example.com
curl -H 'Content-Type: application/json' \
  -H 'Authorization: MediaBrowser Client="Example app", Device="Example phone", DeviceId="example-device-1", Version="1.0"' \
  --data '{"Username":"robin","Pw":"example-password"}' \
  "$BASE/Users/AuthenticateByName"
```

Use the same `DeviceId` every time on one device. Then send the token as a Bearer header:

```bash
export ALLSTARR_TOKEN='the AccessToken from the answer'
curl -H "Authorization: Bearer $ALLSTARR_TOKEN" "$BASE/allstarr/v1/session"
```

<!-- schema: V2SessionResponse -->
```json
{
  "listener": { "id": "3f0c1c52e5a14f6f8f2b7d9e4a6b1c20", "name": "Robin" },
  "serverVersion": "3.0.0",
  "build": "git-1a2b3c4d",
  "features": { "tracks": true, "search": true, "playback": true, "batch": true, "datedPlays": true },
  "dashboard": { "url": "https://allstarr.example.com" },
  "library": {
    "id": "jellyfin",
    "name": "Jellyfin",
    "iconUrl": "/allstarr/v1/providers/jellyfin/icon",
    "glyphUrl": "/allstarr/v1/providers/jellyfin/icon?variant=glyph"
  },
  "libraryAdditions": { "canAddDirectly": false, "requiresApproval": true, "defaultUnit": "song" }
}
```

A `404` here means the client API is off, or this Allstarr fronts a Subsonic server. Only show what `features` lists.

## 2. Search

```bash
curl -N -G -H "Authorization: Bearer $ALLSTARR_TOKEN" \
  --data-urlencode 'q=harbour lights' --data-urlencode 'types=songs' --data-urlencode 'limit=5' \
  "$BASE/allstarr/v1/search"
```

The answer is a stream: one whole JSON object per line, and each line replaces the one before. This is the last line of one, spread out to read (`sections` holds the same hits by kind, left empty here):

<!-- schema: V2SearchSnapshot -->
```json
{
  "revision": 3,
  "done": true,
  "providers": ["deezer"],
  "matches": { "deezer": { "songs": 1 } },
  "sourceNames": { "deezer": "Deezer" },
  "top": null,
  "items": [
    {
      "id": "trk_0193b7a25c1e7b109f002d1c3e4f5a6b",
      "kind": "song",
      "score": 0.97,
      "source": "deezer",
      "sourceName": "Deezer",
      "track": {
        "id": "trk_0193b7a25c1e7b109f002d1c3e4f5a6b",
        "aliases": ["ext-deezer-song-1000001"],
        "isExternal": true,
        "libraryItemId": null,
        "canonicalRecordingId": null,
        "provider": {
          "id": "deezer",
          "name": "Deezer",
          "iconUrl": "/allstarr/v1/providers/deezer/icon",
          "glyphUrl": "/allstarr/v1/providers/deezer/icon?variant=glyph"
        },
        "externalIds": { "deezer": "1000001", "isrc": "ZZEXA2600001" },
        "title": "Harbour Lights",
        "artists": [{ "id": "art_example1", "name": "The Example Band", "aliases": ["ext-deezer-artist-2000001"] }],
        "albumArtists": [],
        "featuring": [],
        "album": { "id": "alb_example1", "name": "Evening Ferry", "title": "Evening Ferry", "aliases": ["ext-deezer-album-3000001"] },
        "disc": 1,
        "track": 4,
        "durationMs": 215000,
        "year": 2026,
        "explicit": false,
        "artwork": { "url": "https://music.example.com/allstarr/v1/artwork/example-cover" },
        "format": null,
        "trackGainDb": null,
        "albumGainDb": null,
        "saved": false,
        "playCount": 0,
        "lastPlayedAt": null,
        "keep": { "state": "none", "progress": null },
        "match": null,
        "lyrics": { "available": false, "format": null, "source": null }
      }
    }
  ],
  "sections": { "songs": [] },
  "late": []
}
```

Keep `id` and use it everywhere below. `isExternal` and `libraryItemId` say whether the listener owns the song.

## 3. Read several things at once

Opening a song page needs the song with its lyrics and, say, the album. That's one batch:

```bash
curl -H "Authorization: Bearer $ALLSTARR_TOKEN" -H 'Content-Type: application/json' \
  --data '{"requests":[
    {"id":"song","path":"/allstarr/v1/tracks/trk_0193b7a25c1e7b109f002d1c3e4f5a6b?views=lyrics"},
    {"id":"album","path":"/allstarr/v1/albums/alb_example1?include=tracks"},
    {"id":"sound","path":"/allstarr/v1/me/sound"}]}' \
  "$BASE/allstarr/v1/batch"
```

The batch itself answers `200`; each read has its own status, so check them one by one. Here the listener has no sound analysis yet (`body` is shortened for the other two):

<!-- schema: V2BatchResponse -->
```json
{
  "responses": {
    "song": { "status": 200, "body": {}, "etag": "\"example-etag-1\"" },
    "album": { "status": 200, "body": {}, "etag": "\"example-etag-2\"" },
    "sound": { "status": 404, "body": { "code": "not_found", "error": "The requested resource was not found." }, "etag": null }
  }
}
```

Store an `etag` with its answer and send it back as `ifNoneMatch` on that request next time. A `304` means what you have is still right.

## 4. Play it

```bash
curl -H "Authorization: Bearer $ALLSTARR_TOKEN" -H 'Content-Type: application/json' \
  --data '{"trackId":"trk_0193b7a25c1e7b109f002d1c3e4f5a6b","tier":"lossless","purpose":"play","client":{"codecs":["flac","aac"]}}' \
  "$BASE/allstarr/v1/playback/resolve"
```

<!-- schema: V2PlaybackResponse -->
```json
{
  "url": "https://music.example.com/allstarr/v1/stream/example-signed-token",
  "expiresAt": "2026-12-01T06:00:00+00:00",
  "playbackId": "0193b7a25c1e7b109f002d1c3e4f5a6c",
  "cacheKey": "example-cache-key",
  "source": { "container": "flac", "codec": "flac", "bitrate": 900000, "sampleRate": 44100, "bitDepth": 16, "isLossless": true },
  "delivered": { "container": "flac", "codec": "flac", "bitrate": 900000, "sampleRate": 44100, "bitDepth": 16, "isLossless": true },
  "transcoded": false,
  "contentLength": 24187500,
  "seek": "bytes",
  "trackGainDb": null,
  "albumGainDb": null,
  "provider": { "id": "deezer", "name": "Deezer" },
  "routeReason": "provider-priority",
  "loweredBy": null
}
```

Give `url` to your player without the token. It's a key to that song for 12 hours, so please don't log or share it. Read `delivered`, not the tier you asked for: it can be lower. Resolve the next song with `"purpose":"prefetch"` a little before this one ends.

A listener's own capacity can run out while other songs play. That's a `503` with `Retry-After`, and the usual error shape:

<!-- schema: ClientApiError -->
```json
{ "code": "unavailable", "error": "The service is temporarily unavailable." }
```

## 5. Report the play

While the app is online, report playback the Jellyfin way (`/Sessions/Playing`, `/Sessions/Playing/Progress`, `/Sessions/Playing/Stopped`), with the same `DeviceId`. Plays heard offline go in one list afterwards:

```bash
curl -H "Authorization: Bearer $ALLSTARR_TOKEN" -H 'Content-Type: application/json' \
  --data '{"plays":[{"trackId":"trk_0193b7a25c1e7b109f002d1c3e4f5a6b","startedAt":"2026-11-30T18:15:00Z","playedSeconds":212,"durationSeconds":215,"playSessionId":"example-play-1"}]}' \
  "$BASE/allstarr/v1/me/plays"
```

<!-- schema: V2DatedPlaysResponse -->
```json
{ "results": [{ "playSessionId": "example-play-1", "state": "counted" }] }
```

Every state is final, `duplicate` included. Only resend after a network error or a `5xx`.

## 6. Stay up to date

```bash
curl -N -H "Authorization: Bearer $ALLSTARR_TOKEN" "$BASE/allstarr/v1/events"
```

```text
id: 1
event: ready
data: {}

id: 2
event: keep.updated
data: {"trackId":"trk_0193b7a25c1e7b109f002d1c3e4f5a6b","aliases":["ext-deezer-song-1000001"],"state":"kept","progress":null,"waitingUntil":null}
```

Remember the last `id` and send it as `Last-Event-ID` when you reconnect. On `resync`, read what's on screen again.

## 7. Add it to the library

```bash
curl -H "Authorization: Bearer $ALLSTARR_TOKEN" -H 'Content-Type: application/json' \
  -H 'Idempotency-Key: example-add-1' \
  --data '{"itemId":"trk_0193b7a25c1e7b109f002d1c3e4f5a6b","unit":"song"}' \
  "$BASE/allstarr/v1/library/additions"
```

<!-- schema: V2LibraryAddition -->
```json
{
  "id": "0193b7a2-5c1e-7b10-9f00-2d1c3e4f5a6d",
  "itemId": "trk_0193b7a25c1e7b109f002d1c3e4f5a6b",
  "unit": "song",
  "state": "waitingForApproval",
  "reason": "Waiting for household approval.",
  "libraryItemId": null,
  "requestedItemId": "trk_0193b7a25c1e7b109f002d1c3e4f5a6b",
  "aliases": ["ext-allstarr-song-0193b7a2-5c1e-7b10-9f00-2d1c3e4f5a6b"]
}
```

Send the same `Idempotency-Key` when you retry and you'll get this addition back instead of a second one. `libraryAddition.updated` and `libraryRequest.updated` tell you when it moves.
