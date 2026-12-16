# Architecture overview

Allstarr is a music middleware service. It presents a Jellyfin or Subsonic-compatible surface, resolves tracks through a provider-neutral capability core, and keeps operational state in SQLite. It uses an existing media server. Library additions write new files only to approved folders; existing backend files remain untouched.

## Runtime invariants

- Exactly one backend protocol is selected for a deployment: Jellyfin or Subsonic/OpenSubsonic.
- SQLite is the only durable database and is required before state-changing workers run.
- Media bytes live on mounted filesystems. SQLite stores identity, ownership, and durable lifecycle records.
- Provider credentials are encrypted before persistence. The encryption key ring is a separate deployment secret.
- Redis, Valkey, mapping JSON files, and cache files are not authorities for runtime state.
- One Allstarr process owns the SQLite file. Optional upstream services are enabled explicitly through `allstarr.sh`.
- An administrator installs extensions from a registry or a direct HTTPS link with its checksum. Allstarr does not ship a bundled extension registry or third-party extension packages.

## State-ownership matrix

| Owner | Authoritative state | Allowed payloads and limits | Never owns |
| --- | --- | --- | --- |
| SQLite | Users, accounts and encrypted secret references; household and personal settings; admin sessions; playlist links, snapshots, source entries, sync runs and memberships; canonical identities, matches and overrides; jobs and schedules; audit events and attempt history; extension registries, packages and permission state; playback, favorites, intelligence and managed-file metadata | Durable business and lifecycle records with explicit ownership, revisions, constraints and migrations | Audio/artwork bytes, extension package bytes, backup archives or encryption key material |
| Filesystem | Managed audio and artwork; target playlist files; kept lyrics sidecars; installed extension package payloads; the encryption key ring; the data-folder identity marker; verified backup artifacts | Rebuildable media cache with bounded size/TTL; atomic staging files beside an allowed final payload | Accounts, sessions, settings, mappings, accepted decisions, playlist membership/order, sync timestamps, health, jobs or events |
| In-process provider health | Latest provider/account/revision/capability observations, cooldowns and sidecar readiness | One volatile owner; normal activity and explicit tests supply observations; cheap sidecar readiness refreshes within a minute | Credentials, media bytes, historical health samples or business records |
| Environment / deployment secrets | Only process-start bootstrap: image/release profile, data-directory location, mounted paths, listeners, bind/trust policy and optional service topology; legacy backend reachability until guided import | Read once before storage opens; saved backend connection and household settings are projected from SQLite before protocol composition | WebUI mutations, per-user credentials, live playlist configuration or any restart-reconciled business state |

The database row is authoritative whenever a filesystem payload has lifecycle metadata. Deleting a cache payload may cause a rebuild; deleting a durable row may not be repaired from cache. Legacy `.env` input is accepted only through the explicit preview/apply migration boundary for product settings and is never reread as live application state. Process-start backend reachability and network bootstrap follow the matrix above.

## Process layout

```text
music client
    |
    v
Jellyfin or Subsonic protocol controller
    |
    +--> local backend proxy
    |
    +--> shared music core: search, provider streams, mixes, catalog merges
    |
    +--> playlist, matching, playback, lyrics, and artwork orchestration
             |
             +--> provider router --> built-in or extension capability
             +--> SQLite --> durable state, jobs, accounts, mappings, events
             +--> filesystem --> cache, downloads, kept files
```

The public protocol controllers preserve client compatibility. Provider metadata and streams pass through the required `IProtocolProviderGateway`; controllers and playback metadata do not select provider services themselves. Public activity metadata and unlinked-principal catalog reads use the same typed router with a public-read actor and cannot resolve account credentials. New application behavior belongs in the typed core, not in protocol-specific controller branches.

## Code ownership

| Concern | Current owner |
| --- | --- |
| Composition and middleware | `allstarr/Program.cs`, `allstarr/Middleware` |
| Provider contracts, registration, selection and routing policy | `allstarr/Providers/Contracts` |
| Built-in providers | `allstarr/Providers/<name>` (Apple, ArtistGrid, Deezer, Last.fm, ListenBrainz, LRCLIB, Monochrome, MusicBrainz, Qobuz, Spotify, Tidal) and `allstarr/Core/Providers` (Apple download and MusicKit, AudioMuse, lyrics sources, Qobuz, Spotify, source checks) |
| Extension control plane and SDK | `allstarr/Providers/Extensions` |
| Shared music behavior across protocols | `allstarr/Core/Music` |
| Protocol gateway, search adapters, and relay shaping | `allstarr/Core/Protocols` |
| Jellyfin and Subsonic response shaping, search ranking and fuzzy matching, dashboard sign-in helpers, startup validation | `allstarr/Services` |
| Native client API and its event stream | `allstarr/Core/ClientApi`, `allstarr/Core/ClientApiV2`, `allstarr/Core/ClientEvents` |
| Canonical track identity and matching | `allstarr/Core/Matching` |
| Playlist ownership and synchronization | `allstarr/Core/Playlists` |
| Favorites and their actions | `allstarr/Core/Favorites` |
| Durable jobs and schedules | `allstarr/Core/Jobs` |
| SQLite model and migrations | `allstarr/Core/Storage` |
| Runtime settings and legacy import | `allstarr/Core/Settings`, `allstarr/Core/Configuration` |
| Provider accounts and encrypted secrets | `allstarr/Core/Identity`, `allstarr/Core/Secrets` |
| Playback, listening signals, scrobbling and listening stats | `allstarr/Core/Playback` |
| Private listening-history imports | `allstarr/Core/ListeningHistory` |
| Private taste and ranking | `allstarr/Core/Music` |
| Followed artists and release inbox | `allstarr/Core/NewReleases` |
| Concerts of followed artists from Ticketmaster: the encrypted key, the place, on-demand lookups and their pacing | `allstarr/Core/Concerts` |
| Optional AudioMuse connection and previews | `allstarr/Core/AudioMuse` |
| Library additions, shared recording and artist tags | `allstarr/Core/Enrichment` |
| Collection migrations from a service account | `allstarr/Core/Migrations` |
| Managed media lifecycle | `allstarr/Core/ManagedFiles`, `allstarr/Core/Downloads` |
| Application cache | `allstarr/Core/Caching` |
| Artwork and provider icons | `allstarr/Core/Artwork` |
| Server health checks and alerts | `allstarr/Core/Health` |
| Good-news notifications: the `IListenerNotifications` hook, batching, quiet hours, templates and channel kinds; delivery stays in the alert job | `allstarr/Core/Notifications` |
| Outbound request guard, problem reports, background task activity and audit retention | `allstarr/Core/Operations` |
| Development-only generated sets, automation and the AudioMuse account adapter | `allstarr/Shelved/Intelligence`, `allstarr/Shelved/AudioMuse`; their tables stay in the SQLite model (`allstarr/Core/Storage`), and the listener scope every build shares is in `allstarr/Core/ListeningHistory` |
| Admin and protocol HTTP surfaces | `allstarr/Controllers` |
| WebUI source and static assets | `webui/`, `allstarr/wwwroot` |

## Sources, accounts, and capabilities

The product term **Source** covers anything that can supply music data or an action. A source can expose one or more typed capabilities: metadata, playlist, streaming, download, lyrics, intelligence, or health (see `ProviderCapabilityKind` in `allstarr/Providers/Contracts/ProviderDescriptors.cs`). Scrobbling to Last.fm, ListenBrainz, Multi-Scrobbler and Koito is built-in delivery, not a source capability.

Built-in and extension capabilities meet at `ProviderRegistry`. Extension IDs may not replace reserved built-in provider IDs.

`EffectiveProviderPolicyResolver` owns each source's use setting (On, Manual only or Off), combining descriptor defaults, household settings and personal overrides. `ProviderRouter` rechecks it for each operation. A manual-only source appears in listener searches and can serve an exact user selection, but it never enters automatic lookups, matching, canonical translation or fallback. Manual provider overrides retain their source ID and external track ID independently of canonical equivalence. Source-use bookkeeping may create an isolated internal recording without importing its ISRC or adding cross-provider aliases. Built-ins and extensions follow the same boundary.

Storage initialization removes retired source settings, lyric selections, diagnostic history and encrypted secrets before saved configuration is projected. Provider preference readers also omit retired IDs from source orders and switches. Kept lyric files and their recording identities remain intact.

### Provider accounts

A **provider account** is an encrypted credential, any non-secret source settings, and an access policy for a source. It can be Personal or Shared. A source can exist without an account when its capability is public. Routing considers the initiating user, capability, account ownership, permission, readiness, and configured priority. Backend library permissions govern local copies separately.

Account ownership is authoritative: a non-null `OwnerUserId` means Personal; null means Shared. The public scope is derived rather than stored independently. Creator identity is audit provenance and never grants access. Administrators manage account records; routing still selects only the requesting user's Personal account or a Shared account. Eligible Personal accounts precede Shared accounts, with deterministic ordering within each audience. Library IDs do not scope accounts.

Audience changes rebind the encrypted secret in the same database transaction and invalidate account discovery caches. Credential leases verify the current account owner, provider, revision, enabled state, secret reference and purpose before decrypting. The household connection toggle controls listener account creation without disabling existing owner management or use.

Public external artwork uses an identity-free `PublicRead` context limited to account-free metadata or a built-in metadata/playlist capability that explicitly supports anonymous reads. It cannot resolve credentials or carry user, account, or job identity. Authenticated artwork uses the viewer's normal provider context; private and virtual playlist artwork remains subject to authorization.

### Users

One deployment serves one household. The `users` table has a stable internal ID and a unique backend type/instance/principal tuple. Successful authentication creates the user; verified backend role and name updates refresh that same row. A protocol observation without role information preserves the last verified role. Disabled users cannot start new requests or execute queued work. WebUI sessions recheck the enabled user and exact backend identity and role; a role change invalidates an older session.

### Built-in catalog notes

Deezer's catalog implements the typed metadata contract directly. Catalog, streaming, and managed-download capabilities share bounded Deezer HTTP handling; streaming and downloads share media preparation and decryption. An unreadable track can use a verified provider alternative while retaining its requested public identity. The alternative's own ID determines its token and decryption key. No default credential or shared cookie state participates in an account-scoped request.

Qobuz's typed catalog and playlist reads use the selected account credential only for that operation; public reads carry no user token. Playlist pages preserve source order, repeated recordings, and global positions. Playlist and album paging are bounded and reject inconsistent offsets. Streaming and downloads share signed media resolution, with quality fallback limited to the requested ceiling. Public bundle discovery publishes the app ID and signing keys together and coalesces refreshes.

Tidal's catalog and streams always use the selected account; there are no public reads. The encrypted account secret holds a refresh token issued to Tidal's public web player client (or a client the account names); `TidalAuthClient` mints access tokens from it, keeps them only in memory per account revision, renews them ten minutes before expiry one at a time, and renews once more when Tidal rejects a token. The dashboard sign-in sends the user to Tidal with a PKCE challenge held in memory for ten minutes; the pasted redirect address is exchanged when the account is saved, and a pasted refresh token is checked by one renewal. Streaming asks for the best tier the request and household ceiling allow. Lossless and lossy tiers are one signed file with real byte ranges; hi-res FLAC arrives as DASH segments, which are relayed in order as one fragmented MP4 whose header length is filled in from the manifest, without byte ranges. Previews and encrypted files are refused. Monochrome remains a separate, account-free source with its own track IDs.

## Shared music core

`allstarr/Core/Music` holds the music behavior both protocols offer, written once against the provider gateway:

| Owner | Responsibility |
| --- | --- |
| `MusicSearchService` | Integrated search for both protocols; see [Integrated search](#integrated-search). |
| `ProviderStreamOpener` | Opens a provider song once through the routed source, wraps the managed cache, and returns a range- and HEAD-aware response. |
| `MusicMixService` | Similar songs and instant mixes seeded from provider songs, albums, or artists. Song seeds use a provider's similar-tracks capability first when it offers one (Deezer uses the seed artist's radio), then `SimilarSongSources`, the one chain of name-only suggestions (Last.fm while its key may read, then ListenBrainz, then Deezer's keyless public catalog) that personal mixes also use for similar songs and tag charts, then the seed artist's albums and songs. Personal taste can softly reorder eligible results; Never exclusions remove them. Native backend mixes retain the backend response. |
| `MusicCatalogMerge`, `MusicTopSongs` | Provider albums missing from a library artist, provider songs missing from a library album, and provider songs that extend an artist's top songs. |
| `StreamingArtistCatalog`, `ArtistServicePages` | One service artist across the listener's services (a same-named artist on another service joins only when the two share an album), and the services' side of the client API's artist page: each linked service artist's details, albums, top songs and similar artists, gathered off the request, kept for ten minutes and refreshed in the background, so the page waits at most 0.7 seconds on a service. Which service artists are a library artist is decided in `Core/Matching` (`LibraryArtistIndex`, `ArtistMusicBrainzIds`): a person's answer, the same MusicBrainz artist id, or songs with the same ISRC, never a name. |

Each protocol dialect keeps what is specific to it: authentication, request parsing, paging and per-type result windows, native backend transport and relays, response rendering, and how failures are described to its clients. Native playback and mix seeds keep the backend's own answer. Provider mixes reuse search's known-recording lookup to prefer accessible native songs with their complete payloads; unreadable native copies retain the provider row.

Unfiltered library artist and album pages use the shared catalog merger to append missing provider children after owned rows. Jellyfin album-parent interception uses a short-lived type hint from prior authenticated reads, scoped to the backend and principal, so ordinary folder and playlist browses do not cause metadata probes. Native fields remain intact, and an empty or failed provider lookup preserves the original response bytes.

### Integrated search

Both protocols run search through `MusicSearchService`. Backend and provider rows are fetched together. Each protocol supplies its backend half through an `INativeMusicSearch` adapter under `Core/Protocols`, which fetches native results with the current viewer's credentials on every request and returns them exactly as the backend sent them. A failed backend search contributes no rows instead of failing the search, and successful tracks, albums and artists are kept when another provider or category fails. The merged native/provider response is not cached, so changing viewers or revoking backend access cannot replay another authorized response; provider-owned metadata caches remain independent of native authorization. Only providers with an executable typed streaming route are eligible for playable search.

`ProtocolProviderGateway` pauses a source's search per account in two lanes: listeners' searches, and background work (library and feed matching, history imports). Three failures in a row pause that lane for the search failure cooldown (five minutes by default); a pause in the listener lane also holds background work off, never the reverse. A rate limit is not a failure: it pauses listener searches only for the source's Retry-After (30 seconds when none is given) and keeps background work away for at least the failure cooldown, so what the source allows next goes to listeners. The Apple Music client holds every request back for Apple's Retry-After, and the extension runtime answers an extension's requests to a rate-limited host locally with 429 until its Retry-After has passed.

Native and provider results share one relevance score, computed before display labels are added. Stronger matches lead regardless of source; native results win equal scores, with each source's original order kept within ties. Jellyfin search hints rank all kinds together before applying their combined limit. Source alternate titles are bounded search evidence on typed metadata and serialized provider songs: provider-page ranking and the final merge use them while keeping penalties from the displayed title and duration, and display-source replacement replaces them too. They never establish recording equivalence, change matching confidence, or appear as added Jellyfin or Subsonic response fields.

Provider songs the listener already owns are replaced by the native copy. Known recordings keep their stable public ID and are projected as native items where the viewer has access; saved copies keep the listener's existing item ID, preferring a favorite. A batched, account-aware identity lookup collapses hits whose accepted links identify the same saved recording; tentative, released, replaced, pinned and unknown links remain separate. The representative follows configured streaming order.

Other copies are one search row only on proof (`MusicSearchService.SameSearchRecording`): the same artist, title, version and explicitness, both lengths known and within two seconds, together with the same ISRC or the same album. A remaster joins only the same remaster. A copy joins a row when it is proven to be any copy in it and its length agrees with all of them, so a source's album and single copies of one recording are one row. Copies without a length, or without a shared ISRC or album, keep their own rows. Live, remix, special editions and ArtistGrid versions remain distinct, and browsing does not merge stored recording identities.

A song whose source said it has no full stream, such as a preview-only upload, is left out of search for a day (`UnplayableSongs`, held in memory). Lyric search lists a recording once by the same proof, keeping the listener's own copy (`LyricsSearchReader` in `Core/ClientApi`).

`MusicAlbumReleases` partitions album copies using catalog aliases, normalized UPCs or complete ordered ISRC lists, with artist, title, edition, track-count and content-rating guards. Title and date alone never prove equivalence. Native payloads and saved identities take precedence without rewriting stored favorites or recording identities. Conflicting explicit and clean editions receive word labels only when both appear. Compact search results may consult at most sixteen exact album details within a shared three-second deadline, using the existing account-scoped metadata cache; saved browsing makes no provider requests.

## Native-server compatibility

Jellyfin and Subsonic/OpenSubsonic remain the behavioral and data authorities for native objects. Allstarr relays native authentication, browse, item detail, artwork, playlists, playback metadata, streams, user data, and session traffic without reshaping their responses. Unknown upstream fields are part of this contract and pass through unchanged.

Allstarr changes a native response only when a documented feature requires it: external search results, provider-neutral matching and routes, virtual or linked playlists, external playback, lyrics fallback, provider additions to Subsonic artist, album, and top-song answers, music-only surface enforcement, or the proxy address used during server discovery. Both protocols relay only music methods: Jellyfin through its music-surface policy, Subsonic through an allowlist that refuses every other method with error 70. Each changed surface must preserve native rows and identities, declare its added or filtered fields, and have a direct-server-versus-Allstarr parity test. A new interception without that contract is a regression.

## Track identity and matching

`TrackIdentityService`, backend library indexing, persisted provider routes, and the playlist orchestration layer are the shared path. Manual match authority is stored separately from automatic catalog evidence, keyed by source provider and source track hash. A nullable owner distinguishes personal and household choices; reads select personal, then household, then automatic. Provider pins store a target route without rewriting canonical identities. Every projection applies the current viewer's library access and account-aware provider order.

Accepted decisions are reusable by automatic matching, interactive matching, synchronization, playback, and event projections. Candidates that satisfy confidence, artist-evidence, duration, and recording-version requirements are selected by local-first/configured streaming priority, not relative confidence windows. Only tentative selection retains preference windows. Cached provider reuse passes through the same decision engine with current local candidates and rejections; it does not force acceptance or overwrite confidence.

All rematching runs through one durable `track-match.rematch` job with a scope: one song, one playlist, everything, or an algorithm change. A matching-algorithm change enqueues one owner-scoped job per version (restarts don't queue it again); it replaces stale automatic decisions in bounded batches while preserving manual authority and append-only history.

Playlist refresh and materialization run through durable playlist links and the `playlist.materialize` job; there is no provider-specific matching coordinator. A one-time import reuses its first published source snapshot and does not read the source provider for later projection or rebuilds; account-bound sources still require their exact source account row for ownership checks, although it may be disabled. Missing-song exports read that same published projection and preserve the viewer's access scope. Keep-all retention fans resolved external routes into idempotent `playlist.retain-track` jobs, reauthorizes download accounts for the exact owner and capability at execution time, and publishes verified files through the managed-file owner.

Public Spotify playlist and user-profile reads use anonymous public-read contexts with no account, while links and published snapshots retain their user owner. Public source metadata does not grant playback access to any account. Spotify operational access tokens stay in memory and are reused until expiry with a 30-second margin. The cache separates account IDs, revisions, secret references and compatibility settings from a shared anonymous token. Concurrent exchanges are coordinated per token scope; an exchange for one account does not block another account or an anonymous cache hit. TOTP secrets are fetched under a separate short lock and cached for five minutes. A rejected token is evicted only from its own scope. Tokens without an expiry are not reused, and explicit credential probes exchange the supplied cookie afresh.

Library indexing discovers all music libraries, optionally restricted by the selected library IDs. Each refresh reads the whole listing (the maintenance service checks every 15 minutes and refreshes an index older than that), so a song skipped or indexed before the media server finished reading its tags is corrected by a later refresh without any action. A song with no artist takes its album artist, or is indexed with an empty artist that matching reads as unknown; only a song without a path, an id, a title or a date is skipped. Local-copy selection uses the current viewer's backend library permissions rather than the identity that indexed the item. Permission results are isolated by backend, viewer and authentication context, expire after 30 seconds, and are invalidated on sign-in. Lookup failures deny indexed local routes; independently authorized provider routes remain eligible. Native playback metadata and artwork require a fresh viewer-filtered item lookup.

Playlist imports use a resolved hybrid view and reconcile one persisted backend destination. New targets are created explicitly, without name-based adoption. The destination choice is stored independently of the assigned target ID, so repeating an import cannot silently switch between new and existing destinations. Destination edits retire all active or pending memberships before the new target is reconciled, so ownership cannot cross playlists. A completed backend write conflicts if the link revision changed while it was running, preserving the newer destination and its ownership.

Playlist snapshot persistence serializes writes for each provider account with a shared process-local lock. Source collection finishes before that lock is acquired, and the database transaction starts only after acquisition. Run one Allstarr process for a deployment; the lock does not coordinate separate processes. Database conflict classification lives in `Core/Storage/DbErrors`, while each operation retains its own bounded retry policy.

## Recording identity

Automatic alternatives qualify individually against the source recording. Matching title, album and duration cannot substitute for compatible artist credits. Different credits may describe the same performance when the source explicitly credits both performers. Catalog maintenance uses stored acceptance evidence to retire unqualified automatic links and restore a previously qualified release where available. Missing evidence leaves the link unchanged; pinned and explicitly selected renditions remain protected.

`TrackIdentityService` owns canonical recordings. Each recording has a stable `PublicId` assigned at creation from the first known source alias, with `ext-allstarr-song-{guid}` as the fallback when no source ID is available, optional `MergedIntoId`, and zero or more `recording_identifiers` rows (ISRC and MusicBrainz recording IDs). Identifier writes go through that owner; exact signals find or enrich one recording. When a used source's existing public ID and verified ISRC resolve to separate compatible recordings, the identity owner merges them with an audit entry. A conflicting MusicBrainz identity, or a provider reporting a different ISRC for a track it served before, leaves that playlist entry's canonical identity unset while collection continues.

Explicit merges retain the earliest-created recording and its public ID, preserve the losing public IDs as redirects, and move identifiers and durable recording references to the survivor without changing provider-account scopes. Protocol search, track details, and track lists publish the known public ID while retaining the actual provider ID for metadata and route selection. Identity lookup and same-recording search grouping are read-only, including Personal account scope checks.

Successful non-HEAD playback creates a missing identity with the literal requested track ID, including legacy IDs. Favorite jobs retain the same literal ID; complete imported playlist snapshots retain each source track ID before publication. Creation and source linking commit together, and repeated uses leave existing manual and suggested associations unchanged. Generated and merged recording IDs resolve through the same authorized provider selector; they do not grant access to another user's Personal account.

The library index resolves proven recordings and exact ISRCs against the viewer's currently accessible libraries, with personal overrides ahead of household overrides. Search returns the complete native backend item after a successful backend read; a denied read retains the external result. Known local recordings use the normal authenticated native metadata and streaming routes. Provider track links remain on `provider_track_identities`.

Allstarr does not mirror a MusicBrainz catalog graph. `MusicBrainzService` is the bounded `/ws/2` client for optional background ISRC lookups. When enabled, hourly discovery queues low-priority durable jobs for recordings with an ISRC and no MBID. Only one exact, unambiguous recording response may add identifiers or merge recordings through the identity owner. Conflicting MBIDs leave all recordings unchanged. A source outage never invalidates an already accepted route; search, playback, scans and match decisions make no MusicBrainz request. Requests leave one at a time, at least a second apart. A busy answer (503 or 429) holds every request back for its Retry-After (two seconds when none is given); a longer hold answers "busy" at once without asking. Enrichment and tag jobs MusicBrainz or Last.fm turned away wait instead of failing: at least the Retry-After, doubling from a minute to an hour, spending neither attempts nor deferrals and shown as waiting rather than as a problem. A job still waiting a day after it first ran retries in the ordinary way, which shows in activity (`Core/Jobs/BusySourceWait`).

Optional Odesli jobs run after a saved match, cache and rate-limit public cross-links, and store exact catalog aliases without replacing existing associations. The shared decision engine reads those aliases as local evidence; new evidence queues an owner-scoped rematch. An Odesli 401, 403, or 410 suppresses uncached requests for one hour; cached links remain usable. Neither upstream is called by the decision engine. Library scan jobs write one `scan.completed` audit row plus one row per created or changed track.

## Library additions, kept files and favorites

Album metadata supplies missing parent album links and release metadata for child tracks, preserving explicit track values before caching. Library promotion refreshes incomplete source metadata, resolves provider-native album IDs, and identifies the selected release track by a unique provider identity or ISRC. Song and album additions use the same release metadata.

Naming profiles require an explicit confirmation; detection only applies a pattern when all sampled paths agree. Preview, queueing and placement reject missing year or track-number fields used by that pattern rather than silently changing its layout. Indexed album folders are checked within the accessible selected library and approved root. A conflicting year requires a per-add destination choice, preserved in the durable request and revalidated before placement. The choice changes naming fields only, preserving source metadata and tags; an existing layout that cannot be reproduced blocks the add.

Original-media import uses the same managed-file owner. A read-only preview seals the mounted file inventory into the import receipt, and a durable administrator-bound job hashes originals outside per-file writer transactions. Imported provenance supplies the recording/file association independently of provider download artifacts. Exact filesystem identities, protected permanent references and SQLite immutability guards retain the original bytes in place. `RecordingKeptFiles` reads both publication provenances through its existing household checks, including merged recording IDs; imported originals never receive sidecar writes or cleanup deletion.

`LibraryDuplicates` owns the library's holding folder: only an intact file Allstarr placed under an approved root moves there, with its lyrics sidecar, and comes back unchanged. A referenced file cannot be marked removed, so in the same transaction as the hold its active managed-file references move to the placed file that stays (added before released) or are released; the hold's timestamp marks the rows released and added, and a restore uses it to take exactly those back. `LibraryBetterCopies` reuses it, including the reference helpers. Its weekly durable scan reads the recording's verified service identities and the library file's format, applies the duplicates version and length rules, and stores proposals in `library_better_copies` without touching files. A swap requires an explicit approval from the song's listener (an administrator for the media server's own songs) and runs as a durable job under that listener's download authority: download, full decode, length and upsampling checks and tag copy happen in a private workspace. The better copy is then placed beside the original through `FilePlacementService`, and the original is held with its managed-file references handed to it; a failed hold changes no reference and sets the better copy aside. The recording handover follows the library refresh, as for additions.

### Kept publication

Household kept publication belongs to `RecordingKeptFiles` and the managed-file owner. A canonical recording route retains its initiating user, source job and verified artifact. The personal source artifact keeps its ownership; the published immutable file has a household scope and no personal source-job link.

Publication checks the current job execution, user, exact provider track, source account revision and verified canonical identity before placement and again before acquiring its lasting reference. Artifact acceptance fully decodes durable audio after size/hash checks; kept publication also compares the original against the expected recording duration before creating a final file. Temporary placement references permit restart recovery and safe cleanup on rejection. SQLite guards preserve the publication lineage. Household reads verify file ownership and bytes independently of the original provider account; public and unknown principals cannot read them. Legacy artifacts without a recorded track binding remain personal and cannot establish a household route.

Kept lyrics reads use the canonical recording or its published source route and the existing household file proof, independently of download mappings and the original source account. Only a regular, exact sibling sidecar is eligible. The durable publication and reuse paths await missing-sidecar generation after committing their references. The writer resolves household sources in a new scope, avoiding a construction cycle with the reader and holding no SQLite writer during provider calls. Cancellation leaves a published copy protected, and a retry can supply its missing sidecar.

A download retry after an account edit uses a new workspace and artifact for the current account revision. The artifact store retains the previous immutable source binding for published copies and reservation recovery. Only the current artifact participates in job reuse. Superseded workspace bytes are discarded when no published route, managed file or placement reservation depends on them; reservation cleanup retries that discard after its grace period. Stale account or job executions cannot supersede a newer artifact.

### Recovery and removal

Before dispatching new claims, the durable worker recovers interrupted job states and awaits resource recovery. The kept owner scans temporary placement reservations in bounded pages. It releases only strictly identified terminal-job reservations whose household scope and original verified artifact still match; pending, retrying and running work stays protected. Release and the resulting grace job commit together. Abandoned unpublished copies require that saved reservation proof again before removal. Recovery does not reactivate source accounts or read credentials, and a source job made active again postpones its cleanup.

Once a job outcome is saved, resource recovery also runs for that exact job, so a failed retry cannot strand its earlier reservation. Recovery failures retry without rerunning the handler or writing completion again. The kept owner checks the completed user, type and execution generation and restricts its scan to that job; ordinary playback jobs do not trigger a household scan. Shutdown leaves the saved outcome available to startup recovery.

The managed-file removal owner can resume an interrupted household deletion after ownership revocation has committed. Recovery requires an unpublished household file with no source-job link, actual active references or kept route. An existing file must still match its recorded root, scope, length, checksum and filesystem identity; private files, replacements and symbolic links are refused. A missing path completes without deleting a later appearance. Placement treats every recorded path, including removed files, as reserved; a later copy receives a new path and ownership identity so old cleanup cannot target it. Caller-owned database transactions cannot authorize physical deletion. Removing a kept hardlink leaves its original source intact.

### Favorites

Favorite mutations save the listener's current intent and enqueue their work in one SQLite transaction. The state points to the accepted event, so delayed workers and clock changes cannot restore an older heart. A newer opposite request cancels queued work and requests cancellation of a running download. Workers recheck the current intent, enabled backend principal and job attempt around awaited work; retries do not apply the saved state twice. An external heart reuses an accessible local recording or a household kept copy before downloading. Its lasting managed-file reference uses the favorite state's stable ID. New publication and existing-copy retention both require the exact current accepted event and executing job attempt. The download executor receives the claimed attempt directly rather than looking up a newer generation after an await.

Favorite acceptance stages existing household references in the same writer transaction as its state, event, actions and durable job. The ownership store stages reference changes without saving or clearing unrelated tracked rows; SQLite triggers retain reference counts. Each favorite state has a stable heart reference. Final release queues a cleanup for twenty-four hours later, and a new heart acquires its reference and cancels cleanup before the download worker runs. Each release lifecycle has a separate cleanup key. The worker rechecks its current execution, actual references and latest release time, then atomically removes zero-interest routes and revokes ownership. Physical deletion follows the committed transaction through the strict removal owner. Cleanup retains the initiating user for history and uses a policy bound only to household kept cleanup, with no provider account or capability; disabling that user does not block housekeeping or authorize ordinary user work.

Administrator-confirmed favorite links reserve one previously authenticated Jellyfin principal and one Subsonic principal. Provider keys share only favorite state, including un-heart tombstones; native favorites and all account, library and listening permissions remain separate. A bounded, administrator-owned durable job combines immutable real favorite intent accepted before linking. Live shared state wins over that initial union. Shared lifecycle generations advance only when the favorite boolean changes, and the generation is checked in the same transaction as kept publication or reference acquisition. Opposite requests cancel stale favorite work and release only its heart references. Synthetic actions never enter shared state. A disabled or changed member cannot act for the group, while its valid peer retains the already shared hearts. Favorite reads use the current viewer's own display snapshot or a placeholder, without borrowing the peer's metadata or credentials.

Missing favorite display snapshots are recovered through low-priority durable jobs. Discovery admits at most 100 outstanding requests, and the singleton handler spaces lookups at least one second apart. It reuses published kept display metadata before provider lookups, performs those lookups outside SQLite writer transactions, and rechecks the listener, accepted favorite event and job attempt before filling an empty snapshot. Requests have three attempts with fifteen-minute retry delays; missing snapshots become eligible again the following week. Favorite list reads never contact providers.

Kept routes retain a bounded display snapshot containing title, artists, album, precise duration and explicit-content information. They never store a complete provider or backend song object, artwork URLs, credentials or source paths in that snapshot. Both protocols read this household display information before consulting provider metadata, including after source-account retirement. Routes without a snapshot fall back to provider metadata.

## External playback selection

`ProtocolProviderGateway.OpenStreamAsync` owns external selection for both protocols, which reach it through `ProviderStreamOpener`; each still parses its own quality request and describes failures in its own format. Authorized household kept files are checked before provider planning and cached route misses. Current canonical identity takes precedence; a unique verified publication source can also resolve a legacy provider ID after its personal source account is retired. Ambiguous published sources are declined.

Identified clients prefer the selected managed-file ID across nonzero ranges. Missing or replaced selections recover through complete authorized cached originals, then normal source selection, including a first request after restart. Direct provider requests without a device identity retain their direct provider route across ranges. `ProviderRouter` authorizes remaining candidates and translates only verified canonical identities. Authorized managed-cache hits are checked before remote opens; `ManagedTrackCacheService` publishes remote bytes under the actual serving provider/track. Routing always comes first, and an actor-scoped route miss never falls back to global credentials.

### Policy and quality

`EffectiveProviderPolicyResolver` reads household provider order, disabled providers, audio quality, and local-preference policy and returns an immutable snapshot. Personal explicit-content and display preferences override their household defaults for the requesting user. Authenticated protocol search, playlist discovery, matching, projection, lyrics, activity, playback selection, and dashboard presentation use that snapshot. `DurableRuntimeSettingsService` validates and commits settings and projects live options through one implementation. Process configuration supplies bootstrap defaults. Provider-order keys and defaults are defined once in `ProviderOrderPolicyCatalog`. A disabled provider cannot be restored merely because it was the catalog source of the requested track.

Protocol playback and managed downloads pass the household quality ceiling through the provider contract. A protocol client's explicit bandwidth or codec constraint may lower that request, but an unspecified client quality does not bypass that ceiling.

Playback selection applies the listener's Fast start, Balanced or Best quality preference to eligible sources, measured audio facts and recent start times. Among sources of the same quality the lowest measured start time goes first; source priority resolves ties between sources that have not been timed. The service a song row forecasts is read from the same ordering, including the demotion of sources whose latest check failed; it cannot foresee which candidate wins a hedged start. One candidate starts first; a second may start after the bounded hedge delay, with the first verified audio winning and the unused candidate canceled. An uncached play with one known source can use cached recording metadata for a one-second availability lookup through the identity owner before hedging. This work never runs on browse paths or overrides manual authority. Cached copies remain subject to account access and source use. An authorized original can supply a lower-bitrate conversion without fetching another provider copy. The opened stream carries a redacted reason code describing selection or fallback, account-resolution class, and cache or remote delivery. That reason is retained in the scoped playback observation and exposed to administrators without account identifiers.

### Streaming cache

Completed streaming-cache references are keyed by resolved provider account, effective quality, provider, and track. Active transfers additionally separate account revisions. The shared gateway authorizes the route before consulting either reference. Physical audio bytes may occupy the same managed cache root, but a mapping from one Personal account cannot authorize another listener.

`ManagedTrackCacheService` owns one ephemeral read-ahead transfer per active scope, its incoming file, independent readers and shutdown cleanup. The gateway serializes cold cache opens for every provider. Ordinary playback starts headers before releasing its producer; disconnecting a reader does not cancel the shared fill. Closing the last reader allows a ten-second seek reattachment window, then cancels the producer. A range beyond the flushed prefix uses an independent upstream range when the selected source supports it; otherwise it waits up to eight seconds for the encoded length and requested offset before publishing response headers. Earlier bytes arriving do not extend that seek deadline. Unknown-length streams keep full HTTP 200 delivery from byte zero until EOF verifies their length.

Provider body reads have an eight-second no-byte deadline after initial audio preparation, which retains its bounded sixty-second first-read window. Short, oversized, failed and abandoned bodies never publish completed mappings. Complete files must decode and agree with their declared and known recording timeline before publication. Original lossless sample counts are checked at sample precision; added duration hints remain distinct from that evidence. The cache identity retains the measured decoded duration so replays and time seeks remain accurate after restart without changing the saved audio bytes. Conversion readers may observe download EOF after length checks while final verification waits for the same process capacity; other readers retain verified completion. A completed download survives reader disposal while that bounded verification finishes. Completed transfer state is signaled even if optional media-fact recording fails; that recording uses the producer lifetime and the original authorized account revision. Host shutdown cancels and awaits owned transfers. Publication preserves the bytes delivered on the first play.

Original-file downloads from sequential sources use the same transfer owner with a separate purpose, account revision and quality scope. Its temporary file preserves the original bytes and permits independent byte ranges, including a seek after the first reader disconnects. It never reads or publishes a durable playback-cache mapping or requests metadata for publication. Completed files remain available for a ten-second idle reattachment window. A transfer accepts new readers for at most five minutes; existing readers can finish a file that has already been verified. Ranged sources retain direct delivery.

The same cache owner reserves audio space before a fill and as unknown-length bodies grow. Completed cache entries, in-progress bytes and temporary original downloads share the configurable audio budget. Reader pins survive publication and retirement until the last response closes. Eviction uses last access and the existing downloaded-song mapping owner, with a nullable filesystem identity and checksum recorded only for newly published disposable cache files. Unmarked legacy files count toward the budget but remain protected, as do kept/downloaded media, unknown files, links and replacements. No second cache manifest authorizes deletion.

### Capacity

`ProviderStreamAdmission` bounds opening and active provider responses per verified backend listener across both protocol paths. `MediaConversionGate` bounds local conversion processes at their spawn owners. Both gates take their live limits from the durable settings projection; lowering a limit affects new admissions. New stream and encoding admissions reject saturation without a queue; completed-file verification may wait up to five minutes for a conversion slot without exceeding the process limit. Local capacity outcomes carry HTTP 503 and Retry-After, remain neutral to provider health and cooldown, and release leases on completion, disposal, cancellation or failure. Native proxy streams do not enter these provider gates.

### Opening and verifying remote audio

Remote opening honors the protocol deadline and the lease's single-retry policy; nonzero and suffix seeks cap opening at eight seconds, including download-backed sources. Before selecting a remote source, the gateway preserves and verifies up to 256 KiB, or the complete smaller file, with a bounded prefix-read budget. Header/probe facts, a decoded sample, advertised format, known duration and the client profile must agree or admit an accepted conversion before response headers. Tail metadata can use a bounded upstream range; non-streamable containers may require complete temporary input. Invalid candidates advance without sending their bytes.

Same-source body recovery renews one-use leases and makes at most three exact Range resumes with bounded backoff, requiring a strong unchanged ETag and exact total/range. Terminal failure ends the response and cools down that source; bytes from another provider are never appended. Cancellation and authorization failures stop selection. Native backend streaming does not enter this path.

Sequential FLAC, MP3 and MP4 bodies pass through bounded shared duration-header guidance lazily, after response headers start and before delivery and cache writes. Only unknown, structurally verified duration fields are filled; existing metadata, sample tables and encoded positions are preserved. Unsupported, malformed, edited or fragmented containers retain their original bytes. An immediate Apple gateway or legacy ID3 prelude on sequential FLAC is removed before both delivery and cache publication, keeping later cached offsets consistent. This guidance supplies a timeline and does not advertise byte ranges.

### Conversion

`ProviderStreamOpener` applies client audio constraints and time offsets for both protocols. Originals that satisfy the profile pass through unchanged. Otherwise one request-owned ffmpeg process produces an accepted AAC, MP3, Opus or supported lossless target at the requested limits, while the shared cache retains the original. Converted responses describe the delivered format and do not advertise original byte offsets or lengths. Cached time seeks retain verified remux/same-codec handling; uncached seeks can encode the incoming stream from the requested time without waiting for the complete fill. Non-streamable MP4 input still requires bounded materialization and full verification. HLS keeps its bounded delivered AAC fragmented-MP4 session; incompatible larger originals are converted before the session buffer. Temporary conversion outputs never replace an original cache entry.

### Playback observations

The bounded `PlaybackDeliveryActivityStore` retains disposable, one-hour stream-open observations, keyed by actor, device and requested item, with exact backend/quality keys for byte-range continuation. These are not durable sessions or match decisions. Original-file downloads use a separate purpose in the same bounded store to retain their exact source across range requests, including canonical playlist IDs and credential-derived URL client identities. These download selections do not mark an item opened, delivered or played and cannot replace a playback observation.

Durable playback signals capture the observation at ingestion; listening events can replace provisional catalog attribution with confirmed source attribution. The observation retains the serving account revision and selected seek behavior. Lazy duration evidence is bound to the originating stream object and cannot replace a newer request or stronger byte-access evidence. Range and time-offset recovery reauthorizes the current account revision before looking up cached media; it cannot reuse another account or revision through a lost selection. A separate cache-only route can ignore upstream operational failures while preserving permissions, source modes, terms and verified identity. That route is used only to read complete cached audio, never to open an upstream lease. No credential or media URL is stored in the observation. See [client compatibility](../operations/client-compatibility.md#external-song-labels-and-playback-sources) for presentation and device/seek limitations.

## Lyrics

Shared lyrics resolution follows the household lyrics order and the exact listener's effective availability policy. Native backend results enter that same selection loop through request-scoped, authorized callbacks. Media-server lyrics are movable rather than fixed ahead of providers, and the selected native response retains its original dialect fields. Native song metadata must identify the requested item before it can be sent to another source. The catalog provider does not jump ahead of the saved order.

Automatic lookup starts up to four eligible remote sources together, giving earlier sources a short priority window before returning a lower-priority answer. Saved order ranks answers before word, line or plain timing quality; an earlier plain answer can beat a later timed answer. Rate-limited sources join parallel lookup only with recent healthy checks. Owned, bounded late attempts may finish and populate the existing cache. Unneeded cross-service discovery waits until known attempts have finished without an answer. A source failure permits fallback, while cancellation stops new work.

Lyrics selection reuses verified saved recording aliases. When configured, optional identity discovery can query metadata through the existing cross-service lookup after known attempts fail. SpicyLyrics uses known Spotify identities without initiating that lookup. Native canonical identity comes from the authorized library index. A missing exact source ID can use the same account-aware identity router for Apple and extension lyrics, without starting new matching work. The host stamps the selected source ID; provider metadata cannot impersonate a native backend result.

Recording-specific source preferences are durable rows keyed by the real canonical recording, with personal choices taking precedence over household choices. An available explicit choice may select plain text; an unavailable or disabled choice falls back to automatic selection without being deleted. Writes compare both layers' revisions and require a fresh full-content preview revision. Recording merges preserve compatible choices and reject conflicting choices in the same scope. Household previews and kept-sidecar publication use household order and only shared or anonymous sources; they never publish a listener's personal source content.

Provider lyric results may retain immutable timed lines and source segments alongside rendered LRC. Times use .NET tick precision; optional source durations, background flags and synthetic-alignment flags stay distinct from unknown values. Segments may represent syllables or chunks, so the host does not infer whole-word boundaries or missing durations. Timing is bounded and stored with the full response in the existing file cache. Availability-only projections omit both text and timing. Jellyfin and Subsonic continue to receive their normal line lyric responses; auxiliary timing does not change those wire contracts.

## Startup and setup

Before protocol composition, `StartupConfiguration` runs the existing storage/restore initializer and projects saved household settings through the existing settings catalog. The main host reuses that readiness state. A fresh host serves health and the first backend step without a configured URL; playlist targets report unavailable without contacting a server. `BackendSetupService` verifies a native administrator outside the writer, then saves a create-only connection and optional purpose-bound encrypted service token atomically. Its response completes before the process restarts to compose the selected dialect.

Setup and upgrade share `OnboardingStateService` and the server-owned `SetupGuide` checklist. Per-user reviewed/skipped steps, completion and optimistic revisions use the existing onboarding row. `LegacyConfigurationController` owns bounded uploaded/mounted previews and explicit import application; import receipts complete only their guide step. Product settings remain with their existing owners rather than being copied into wizard-specific configuration. The WebUI shows the checklist as the setup guide, which first-run setup opens and Settings → Backups and health links to, with reviewed/skipped progress and recovery actions. Restarting saves set a process-local pending flag before the response completes; dashboard polling waits for health and a non-pending new process before resuming.

## Durable work

State-changing background work uses the durable job queue, schedules, restart recovery, retries, cancellation, and owner authorization under `Core/Jobs`. A process-local task is not an acceptable owner for matching, downloads, playlist synchronization, scrobbling, or extension lifecycle work.

One worker owns all in-process executions. Once storage is ready, it immediately requeues work interrupted by the previous process; elapsed time cannot steal a running job. Each claim increments an execution generation, so a stale handler cannot report progress or complete newer work. Interruptions do not spend the provider failure budget. A persisted cancellation remains effective across restart. Temporary storage failures retry recovery or persistence of the produced result without rerunning a finished handler.

The job row holds current state and the latest attempt's timestamps and outcome. Completed attempts are appended transactionally to the existing audit ledger with an exact job subject and initiating user; there is no separate attempt table or heartbeat write. History follows event retention, while the job row retains its latest state and error.

Activity's Jobs and History views read that same job row and audit ledger with owner-scoped queries, stable time-and-ID cursors, server-side state/type filters and bounded attempt pages. Deferred work is a scheduled retry whose latest outcome is deferred. Read projections sanitize older errors and permit only known progress fields; job payloads and credential configuration never enter the view. The Tasks view uses existing playlist schedules and sync runs. Automatic maintenance loops retain their own scheduling and record completed passes in the audit ledger through `BackgroundTaskActivity`; its in-memory running state is disposable, and its next-check estimate does not control execution. The existing update stream and reconnect refresh serve all three views.

Ordinary queued work has an explicit initiating user, including scheduled work using a Shared account. Two built-in maintenance exceptions have no user, provider account or capability: `storage.verify-files` can verify already owned files, and `storage.backup` can snapshot the household database and key ring. Their exact policies and execution guards cannot authorize provider work. The household schedules with no listener owner are `storage.backup`, the daily lyrics refresh, and the built-in housekeeping schedules in `Core/Jobs/UpkeepSchedules.cs` (the hourly MusicBrainz lookup discovery and the hourly wanted-song retry check); their jobs carry no user, provider account or capability, and a failed run is recorded on its job while the next occurrence still runs. All other schedules retain their required user ownership.

Enqueue and each execution attempt verify that the user is active and the exact saved account remains enabled, owned or Shared, at the saved revision, registered for the requested capability, and bound to a valid credential purpose. Retries never substitute another account. The encrypted secret store rechecks the account and credential again when opening a lease. Listener activity, progress, and event feeds use the recorded user; a shared correlation ID grants no access. Revoked sessions close their live event stream. Each playback report is its own job; finished playback jobs and their ledger history expire with the event-log retention period (see [storage](../operations/storage.md#event-log-and-job-retention)).

Startup opens the SQLite file on local disk, enables WAL, applies pending migrations, and checks schema compatibility and integrity before marking storage ready. Every connection enables foreign keys, normal synchronization, and a five-second busy timeout. Durable workers wait for readiness. Run one application process per deployment; network filesystems are unsupported.

### Backups

`DurableBackupService` owns manual and daily scheduled snapshots, archive verification, restore staging and retention. Manual and scheduled admission share the durable job system. `backup_artifacts` records the reserved artifact, job lineage, captured policy, storage and filesystem identity, checksums and publication result. Retries reuse the reservation and never claim an unregistered file found after interruption. The portable ZIP format remains independent of this ownership ledger. Archive readers pin files against retention; deletion requires current ownership, identity and content proof. Daily and ISO-week retention select a union of scheduled artifacts, with a separate manual count. Legacy and unclaimed files remain protected. A missing optional archive destination fails its backup work without blocking native proxy startup. See [storage operations](../operations/storage.md) for destination and recovery behavior.

### Health checks

`HealthSmokeService` owns scheduled health checks. Configuration uses the existing job schedule; results and legacy temporary-state cleanup live in `health_smoke_runs`. Jellyfin schedules use an enabled administrator as their durable owner and the configured deployment API key for direct, read-only server requests. User tokens are refused. The probe reads server information, native library metadata and bounded media samples without entering human listener authentication or sending playback reports. Native server coverage is separate from provider diagnostics and music-app behavior. Missing optional media is neutral. Manual and scheduled admission share a storage transaction, configuration revisions fence stale work, and administrator/backend scope is rechecked before execution. The HTTP client refuses redirects and public results expose safe reason codes.

Subsonic retains its optional listener/protocol probe. The persisted synthetic designation survives disabling that monitor and is rechecked by playback acceptance, scrobble delivery and recovery. Temporary favorite and playlist mutations are checkpointed and cleanup is restricted to the saved run identity, backend instance and temporary playlist name. Legacy Jellyfin listener schedules cannot start new runs; recovery disables them and retains their credential only while admitted cleanup needs it. Results and alert jobs commit together, with two consecutive failures opening an alert and a real passing step closing it. Optional webhook delivery uses a bounded durable job and rechecks the current destination; clearing or replacing it stops delivery to that retired address. Run history records which mode was checked.

## Cache and media

Application cache metadata lives only in bounded process memory (16 MiB, 10,000 entries, 1 MiB per entry). Artwork, its descriptors, and lyrics use the bounded file cache. Restarting clears memory entries; file entries retain their absolute expiry. Neither cache tier owns durable records. Settings → Storage and speed reports memory and disk usage and supports category-specific cleanup.

Media assets should be resolved through shared cache policy and key namespaces. Provider tokens, credentials, and signed URLs must not appear in keys, logs, or diagnostics. Every cache key namespace, with its category, storage tier, lifetime and size limits, is registered in [`allstarr/Core/Caching/ApplicationCachePolicyRegistry.cs`](../../allstarr/Core/Caching/ApplicationCachePolicyRegistry.cs); add a new namespace there.

Playlist source entries, order, matches, decisions, sync timestamps and sessions never use cache keys. Their read models are rebuilt from SQLite. Provider health is volatile: restarting clears observations and cooldowns; normal activity and explicit tests rebuild account status without background account or media probes.

## Client API

The [client API](../api/README.md) runs on the Jellyfin music listener and is off until an administrator turns it on. Its resources live under `/allstarr/v1`, with a shared track shape, optional views and batched GET reads. Reading metadata never opens audio. Explicit playback resolution returns a signed, expiring media link. Requests to `/allstarr/v2`, where the same API used to live, are rewritten to `/allstarr/v1` before any other middleware runs (`LegacyClientApiPathMiddleware`), for apps built before the move; the older API that used `/allstarr/v1` before has been removed.

## WebUI

The WebUI is a Svelte 5 and SvelteKit static SPA built from `webui/`. ASP.NET serves its hashed assets on the administration port and remains the sole owner of API, authentication, and authorization behavior.

## Optional upstream services

- Spotify lyrics use the native account-bound capability and the existing Spotify token exchange. Its bounded transport and parser are shared with explicit account probes; no lyrics container is required. Playback prefetch uses the same listener-scoped lyrics resolver as protocol requests. Kept-sidecar generation uses its household scope.
- SpicyLyrics uses an operator-provided account key and verified Spotify track identities. Its fixed-origin transport carries typed catalogue and contributor credits through ordinary resolution and WebUI previews. Cached responses are bound to the actor, account, account revision and track, with authorization before reuse and an absolute maximum age of thirty days. Diagnostic checks bypass content caching. Permanent sidecar resolution excludes this source while preserving other household fallbacks.
- Apple download uses a legally obtained Apple package, the upstream provider/wrapper, and Allstarr's thin compatibility layer through the native `apple` profile.
- The session verifier (on by default; `./allstarr.sh disable sessions` turns it off) is a Chromium sidecar that completes approved extension sign-in challenges when a saved sign-in expires or reaches its renewal limit. It has no published port, durable volume, application data mount or provider credentials. See [the session verifier](../../sidecars/session-verifier/README.md).

Allstarr distributes only its own integration layer. Optional upstream code and artifacts remain owned and distributed by their original projects.

## Related documents

- [Configuration](../operations/configuration.md)
- [Deployment profiles](../operations/deployment-profiles.md)
- [Storage](../operations/storage.md)
- [Extension SDK v1](../extensions/sdk-v1.md)
- [Client compatibility](../operations/client-compatibility.md)
