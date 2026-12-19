# Provider contracts and routing

This folder owns the provider-facing contracts shared by built-ins and the SDK v1 bridge, together with
provider and account selection. Identity translation, recording persistence, and Jellyfin and Subsonic
response projection stay in their own layers.

The first contract version covers metadata, streaming, download, playlist, lyrics, intelligence, and health. Each call gets
an explicit `ProviderExecutionContext`, so provider code never has to discover the actor, account, library,
policy, deadline, cancellation token, or idempotency key from ambient HTTP state.

Anonymous public artwork uses the identity-free `PublicRead` actor. Routing accepts it only for metadata
declared `ProviderAccountRequirement.None`, or built-in metadata/playlist capabilities that explicitly opt into public reads with an optional account. Public requests cannot carry account or revision hints or resolve a provider account. Each adapter still rejects private resource operations without its selected account. Track, album, and artist artwork uses the existing metadata lookups; public playlist covers use the
optional `GetPlaylistArtworkAsync` metadata hook, which returns `NotSupported` by default. Private playlist
capabilities continue to require the authenticated viewer and an eligible account.

Built-in registrations may reserve explicit compatibility aliases. Routing resolves them before account selection and identity translation; extensions cannot claim those aliases. Apple keeps `apple-download` and `applemusic` readable while its one implementation uses the existing `apple-musickit` account identity. Catalog protocol IDs retain the `apple-download` prefix.

`ProviderIds` owns the provider ids code compares by name and every mapping of older Apple spellings. Please use its
constants and helpers instead of string literals. It keeps the Apple catalog identity (`apple-musickit`) apart
from the Apple download identity (`apple-download`), and names each narrower mapping some readers still apply
(the legacy file spellings, the compact playback key) rather than folding them into `Canonical`.

External IDs keep the provider, resource kind, catalog, and opaque source value separate. They never contain
account access. Cross-provider use needs a verified identity link supplied by the host.

`ProviderOutcome<T>` is the only provider result shape. Provider implementations classify safe failures and
keep raw response bodies, credentials, signed URLs, cookies, and authorization headers inside their adapter.

`ProviderDescriptor` is metadata. It does not implement a capability. `ProviderRegistry` validates SDK v1
hooks, settings, permissions, account requirements, support state, and package-relative entry points, then
returns providers in stable ID order. An operational descriptor is accepted only with exactly one implementation
of its declared typed interface. Legacy-only built-ins stay visible as `ConfiguredOnly` or `Unavailable` and are
not routable.

`ProviderRouter` applies provider policy, account scope/revision, capability state,
health/circuits, sidecar readiness, quality, deadline, and durable download rules before returning an ordered
plan. Cross-provider track candidates require an exact verified translation from `TrackIdentityService` in
`Core/Matching`. Missing or ambiguous identity links never trigger a guessed fallback. Managed downloads log
the selected provider and fallback, stop, or success outcome through structured logging. Account identifiers,
opaque provider track IDs, credentials, and signed media URLs are excluded from those route logs.

Deezer public metadata was the first built-in capability adapter. Current built-ins and verified SDK v1 packages
use the same typed IDs, outcomes, registry ownership, and routing boundary. Capability support remains
provider-specific and is reported by the support catalog.

Focused contract tests live in:

- `ProviderExecutionContextTests`
- `ProviderIdsTests`
- `ProviderRegistryTests`
- `ProviderCapabilityContractTests`
- `ProviderRouterTests`
- `TrackIdentityServiceTests`
- `ProviderCatalogMetadataTests`
- `DeezerProviderTests`
- `QobuzProviderTests` and `QobuzProviderPagingTests`
- `TidalProviderTests`
