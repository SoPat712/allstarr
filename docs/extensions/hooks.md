# Extension hooks

This is the reference for writing `index.js`: what each hook receives, what it returns, and what a script can use while it runs. The package layout, manifest, permissions and signed sessions are in [Extension SDK v1](sdk-v1.md). If you're starting from nothing, copy the [example](#a-complete-example) and change the addresses; it's run by Allstarr's own tests, so it works as written.

## A complete example

Two files in the root of a ZIP make an extension. This one searches a made-up catalog and plays its songs.

`manifest.json`:

```json
{
  "id": "example-provider",
  "displayName": "Example provider",
  "version": "1.0.0",
  "sdkVersion": "1",
  "entryPoint": "index.js",
  "description": "Searches and streams the example catalog.",
  "capabilities": [
    { "kind": "metadata", "hooks": ["searchTracks", "getTrack"], "accountScopes": [], "accountRequired": false },
    { "kind": "streaming", "hooks": ["getStreamLease"], "accountScopes": [], "accountRequired": false }
  ],
  "permissions": [
    { "kind": "network", "value": "https://api.example.com/", "required": true },
    { "kind": "network", "value": "https://media.example.com/", "required": true }
  ],
  "settings": []
}
```

`index.js`:

```js
const API = "https://api.example.com/v1";

function get(path) {
  const response = fetch(API + path, { headers: { Accept: "application/json" } });
  if (!response.ok) throw new Error("The example catalog answered " + response.status);
  return response.json();
}

function toTrack(song) {
  return {
    id: String(song.id),
    title: song.name,
    artists: [{ name: song.artist.name, id: String(song.artist.id) }],
    albumId: String(song.album.id),
    albumTitle: song.album.name,
    durationMs: song.seconds * 1000,
    isrc: song.isrc,
    artworkUrl: song.album.cover,
  };
}

registerExtension({
  searchTracks(request) {
    const query = new URLSearchParams();
    query.set("q", request.query);
    query.set("limit", request.page.limit);
    if (request.page.cursor) query.set("after", request.page.cursor);
    const page = get("/search?" + query.toString());
    return { items: page.songs.map(toTrack), nextCursor: page.next };
  },

  getTrack(request) {
    return toTrack(get("/songs/" + encodeURIComponent(request.id)));
  },

  getStreamLease(request) {
    const file = get("/songs/" + encodeURIComponent(request.trackId) + "/file");
    return {
      leaseId: file.token,
      sourceUri: file.url,
      expiresAt: file.expires,
      supportsByteRanges: true,
      supportsSeeking: true,
      retryBehavior: "RefreshLease",
      media: { mimeType: "audio/flac", container: "flac", codec: "flac", sampleRate: 44100, bitDepth: 16, channels: 2 },
    };
  },
});
```

To try it, zip the two files, put the ZIP at an HTTPS address, and choose **Sources → Services → Add extension → From a link** with the link and the ZIP's SHA-256 (`shasum -a 256 example-provider.zip` or `sha256sum example-provider.zip`).

## How hooks run

- A hook gets one object and returns one object. Both cross the boundary as JSON, so dates are ISO 8601 strings and functions or class instances don't survive.
- Hooks are synchronous. `fetch` returns its response directly, and a hook that returns a promise doesn't work, so leave out `async` and `await`.
- Every hook listed in the manifest must be a function on the registered object.
- Throw an error when something went wrong. Allstarr treats it as a temporary failure, moves on to another source and tries yours again later. Returning nothing means the hook isn't supported.
- A download has five minutes and every other hook twelve seconds; when the listener's request has less time left than that, so does the hook. `utils.getResolutionRemainingMs()` says how much is left.
- A request is at most 1 MiB and an answer at most 4 MiB (4,194,304 characters).
- `initialize(config)` and `cleanup()` are optional. `initialize` runs when a script engine starts and gets an empty object. Allstarr can start more than one engine for an extension, and it replaces an engine nobody has used for 20 minutes with a fresh one to free its memory, without calling `cleanup`. An engine that has worked for one provider account is never used for another. So keep nothing in a global variable that a new copy couldn't rebuild; `storage` keeps what has to last.

IDs are always strings in what you receive, and they're your own: whatever `searchTracks` returns as `id` comes back as `id` or `trackId` later. A field marked **required** below makes the item invalid when it's missing. Leave out optional facts you don't know; never guess an ISRC or a length, because matching trusts them.

## Metadata

| Hook | Request | Answer |
| --- | --- | --- |
| `searchTracks`, `searchAlbums`, `searchArtists` | `query`, `page: {limit, cursor}`, `market` | a [page](#pages) of tracks, albums or artists |
| `getTrack`, `getAlbum`, `getArtist` | `id`, `expectedSnapshotVersion` | one track, album or artist |
| `lookupByIsrc` | `isrc`, `market` | one track |
| `getArtistAlbums`, `getArtistTracks` | `id`, `page: {limit, cursor}`, `expectedSnapshotVersion` | a page of albums or tracks |

`getTrack` must answer with the song that was asked for: another `id` counts as not found. A search whose `fetch` failed counts as failed even when the hook returns a page, so an outage never looks like "no results".

### Pages

`{items, nextCursor?, isPartial?, snapshotVersion?}`. `nextCursor` is any string that means something to you; Allstarr hands it back as `page.cursor`, and leaving it out ends the list. An item that doesn't fit its shape is left out and the rest of the page is kept.

### Track

| Field | Type | |
| --- | --- | --- |
| `id`, `title` | string | **Required.** |
| `artists` | `[{name, id?}]` | **Required**, at least one. |
| `albumId`, `albumTitle` | string | Send both when you have them, so apps can open the album. |
| `durationMs` | integer | Matching leans on it. |
| `isrc`, `upc` | string | |
| `isExplicit` | boolean | Leave it out when you don't know. |
| `artworkUrl`, `artworkRevision` | string | A public `https` address; change the revision when the picture changes. |
| `trackNumber`, `discNumber`, `totalTracks`, `totalDiscs`, `year`, `bpm` | positive integer | |
| `releaseDate`, `genre`, `composer`, `label`, `copyright`, `musicalKey`, `notes` | string | |
| `genres`, `contributors` | list of strings | |
| `albumArtist`, `albumArtists` | string, `[{name, id?}]` | |
| `spotifyId`, `providerIds` | string, object | The same song's ids elsewhere, for example `{"musicbrainz": "…"}`. |
| `media` | `{mimeType, container, codec, bitrate?, sampleRate?, bitDepth?, channels?}` | |
| `bitrate`, `size` | integer | |
| `replayGain` | `{trackGain?, albumGain?, trackPeak?, albumPeak?}` | |
| `snapshotVersion` | string | |

### Album

`id`, `title` and `artists` are **required**. Optional: `trackCount`, `tracks` (a list of tracks, in order), `artworkUrl`, `artworkRevision`, `year`, `releaseDate`, `genre`, `label`, `notes`, `isExplicit`, `upc`, `edition`, `releaseType`, `providerIds`, `lastFmUrl` and `snapshotVersion`.

### Artist

`id` and `name` are **required**. Optional: `artworkUrl`, `artworkRevision`, `biography`, `genres`, `providerIds`, `lastFmUrl` and `snapshotVersion`.

## Links

A package with `urlPatterns` also needs a `handleUrl` function. It isn't listed under a capability. It receives `{url}` and returns `{type, id}`, where `type` is `track`, `album`, `artist` or `playlist`. Return `null` for a link that isn't yours.

## Streaming

`getStreamLease` receives `trackId`, `requestedQuality` and `rangeStart`. The quality is `Any`, `DataSaver`, `Lossy`, `Lossless` or `HighResolution`: treat it as the most the listener wants, not the least.

| Field | Type | |
| --- | --- | --- |
| `leaseId` | string | **Required.** Your name for this answer. |
| `sourceUri` | string | **Required.** The audio file, on an approved network origin. So is every redirect it takes. |
| `expiresAt` | ISO 8601 time | **Required.** When the address stops working. |
| `media` | object | **Required**, with `mimeType`, `container` and `codec`; optionally `bitrate`, `sampleRate`, `bitDepth` and `channels`. |
| `supportsByteRanges`, `supportsSeeking` | boolean | Say `true` only when the server really answers range requests. |
| `retryBehavior` | string | **Required.** `DoNotRetry`, `RetrySameLeaseOnce` or `RefreshLease` (ask you for a new address). |
| `qualityDowngradeReason` | string | Why the quality is lower than asked. |

Allstarr's server opens the address, not the music app, so an address tied to one IP works as long as it's the server's. Encrypted audio is refused here; a service that encrypts its files needs the download hooks.

`probeStream` is optional. It receives `trackId` and `requestedQuality`, and returns `{available, observedAt, media?}` without opening audio.

## Downloads

A package can offer downloads instead of streaming. Allstarr then plays its songs from the downloaded file, so a song starts once your hook has finished: keep it quick, or offer streaming when the service allows it.

`checkAvailability` receives `trackId`, `requestedQuality` and, for playback, `prepareForStreaming`. It returns:

- `state` (**required**): `Available`, `Unavailable`, `RegionRestricted`, `AccountRequired` or `Incompatible`.
- `availableQualities`: a list of the quality names above.
- `estimatedBytes`: an integer.

`download` receives `trackId`, `requestedQuality`, `durableJobId`, `workspaceId`, `idempotencyKey` and `prepareForStreaming`. Fetch the file with `artifacts.download`, then hand its facts back:

```js
download(request) {
  const file = get("/songs/" + encodeURIComponent(request.trackId) + "/file");
  const saved = artifacts.download(file.url, "song.flac", {});
  return {
    artifactId: saved.artifactId,
    sha256: saved.sha256,
    sizeBytes: saved.sizeBytes,
    verified: saved.verified,
    media: { mimeType: "audio/flac", container: "flac", codec: "flac" },
  };
}
```

When a download can't work, the text of the error you throw decides what happens next, so say it plainly: `rate limited` (add `retry_after_seconds=60` when you know the wait), `verification required`, `track not found`, `service unavailable`, or `decryption failed` or `preview` when the audio itself can't be used. Other text usually counts as a temporary failure.

Allstarr checks the file on disk against that answer and refuses it when the hash or size differs. For files that need joining, decrypting or remuxing first, see [download compatibility](sdk-v1.md#download-compatibility).

## Playlists

| Hook | Request | Answer |
| --- | --- | --- |
| `getUserPlaylists` | `limit`, `cursor`, `sourceUserId?` | a page of playlist summaries for the connected account |
| `searchPlaylists` | `query`, `page: {limit, cursor}` | a page of playlist summaries |
| `getPlaylistTracks` | `playlistId`, `page: {limit, cursor}`, `expectedRevision` | `{playlist, tracks}`: the summary and a page of entries |
| `resolveArtwork` | `playlistId`, `revision`, `maximumBytes` | `{artworkUrl, revision}` |

A summary needs `id`, `name`, `owner: {providerUserId, displayName?}` and `sourceRevision`, a string that changes whenever the playlist does. `description`, `artworkUrl`, `artworkRevision`, `trackCount` and `sourceETag` are optional. With `resolveArtwork` declared, Allstarr asks for a cover only when the summary has an `artworkRevision` or `hasArtwork: true`.

An entry needs `position` (counting from 0 across every page) and `trackId`. Add `title`, `artists`, `albumTitle`, `albumId`, `durationMs`, `isrc` and `isExplicit`, or a whole track under `metadata`, so Allstarr can match the song without asking you for each one. Keep repeated songs: they're separate entries with their own positions.

## Lyrics

`fetchLyrics` receives `trackTitle`, `artistNames`, `albumTitle`, `durationSeconds`, `providerTrackId`, `canonicalRecordingId`, `preferredFormat` and `availabilityOnly`. It returns:

- `availability` (**required**): `Available`, `Unavailable` or `Restricted`.
- `source` (**required**): the name to credit.
- `format`: `PlainText`, `LineTimed` or `WordTimed`.
- `content`: the lyrics, as LRC for the timed formats. Leave it out when `availabilityOnly` is true.
- `revision`: a string that changes when the lyrics do.

## Health

`probeMetadata`, `probePlaylist`, `probeStreaming`, `probeDownload` and `probeIntelligence` receive `targetCapability`, `nonDestructive` and sometimes a sample to try (`sampleQuery`, `sampleIsrc`, `sampleId`). They return `{status, observedAt, latencyMs?, safeCode?}`, where `status` is `Healthy`, `Degraded`, `Unavailable` or `Unauthorized` and `safeCode` is a short code with nothing private in it. A probe must never change anything.

## What a script can use

| Name | What it does |
| --- | --- |
| `fetch(url, {method, headers, body})` | One HTTPS request to an approved origin. Returns `{ok, status, statusText, url, headers, body, error}` with `text()`, `json()` and `arrayBuffer()`. |
| `http.get`, `post`, `put`, `patch`, `delete`, `request` | The same requests, returning the plain response object. |
| `storage.get(key)`, `set(key, value)`, `remove(key)` | Small strings kept between runs, separately for each provider account. Needs a `cache` permission for the key. |
| `secrets.get(key)` | A placeholder for a saved secret, to put in a request header or body; Allstarr swaps in the value as it sends. Needs a `secret` permission for the key. |
| `session.signedFetch(method, path, body, headers)`, `session.status()` | Requests signed with the package's [signed session](sdk-v1.md#signed-sessions). |
| `artifacts.download(url, name, headers)` | Saves a file for a `download` answer. |
| `file.*`, `ffmpeg.convert` | Work on files inside one download; see [download compatibility](sdk-v1.md#download-compatibility). |
| `matching.*` | String similarity, normalization and length comparison. |
| `utils.*` | `sleep`, `md5`, `sha256`, `hmacSHA1`, `base64Decode`, `appUserAgent`, `appVersion`, `getResolutionRemainingMs`, `isRequestCancelled` and more. `appUserAgent` and `appVersion` name the SpotiFLAC app Allstarr is compatible with, not Allstarr itself. |
| `log.debug`, `info`, `warn`, `error` | Lines in the extension's own log. Please never log a token. |
| `URL`, `URLSearchParams`, `TextEncoder`, `TextDecoder`, `atob`, `btoa` | As in a browser. `URLSearchParams` takes a query string, not an object. |

There's no `require`, `import`, `setTimeout` or DOM, and no access to the host.

After a `429`, Allstarr answers further requests to that host with `429` itself until the service's `Retry-After` has passed, and a route that keeps failing gets `503` for a while. Check `response.ok` and let the hook fail; retrying in a loop only uses up its time.

One gap to know about: a native package can read its secret settings through `secrets.get`, but there's no call yet for the value of an ordinary, non-secret setting. Converted SpotiFLAC packages get theirs in `initialize`, the secret ones only while their `secret` permission is approved.
