# Contributing to Allstarr

Contributions are welcome, and thanks for taking a look! Allstarr sits in the middle of authentication, personal provider accounts, media files and two compatibility surfaces, so a change that looks small can have a pretty wide blast radius. Please keep changes focused, and show that the behavior you touched works.

## Development setup

Clone the repository, then install the .NET 10 SDK (CI uses 10.0.405) and Node.js 22 or later for the WebUI. Allstarr is developed on the `dev` branch; `main` holds the latest release, and `beta` the latest beta when one is being tested. The developer script builds and runs the full stack from source:

```bash
git clone --branch dev https://github.com/SoPat712/allstarr.git
cd allstarr
./tools/develop.sh mode source
./tools/develop.sh up
```

The script combines the standard Compose file with `tools/docker-compose.source.yml`. `./tools/develop.sh up` builds your current checkout. `./tools/develop.sh update` needs a clean tracked tree on a tracked branch; it fast-forwards it and builds before recreating the containers. To go back to published images, run `./tools/develop.sh mode release`. Optional profiles you saved with `./allstarr.sh enable` work in source mode too.

You don't need any deployment overrides in `.env`: on first startup, you choose and verify the backend in the dashboard. `BACKEND_TYPE` and `JELLYFIN_URL` or `SUBSONIC_URL` are optional startup defaults, and a saved connection wins over them. See [deployment](docs/operations/deployment-profiles.md).

If you run the application directly instead, set `Storage__DataDirectory` to a throwaway local folder and follow [docs/operations/storage.md](docs/operations/storage.md).

```bash
dotnet restore allstarr.sln
dotnet build allstarr.sln
dotnet test allstarr.sln
```

## Before you change code

Before you start, please read [README.md](README.md) for supported behavior, the [documentation map](docs/README.md), the [architecture overview](docs/architecture/overview.md), and the operation or module document that owns the area you're changing. WebUI changes also follow [DESIGN.md](DESIGN.md). When the documentation disagrees with running code, migrations, tests or checked-in configuration, the code side is the one that's right; fix the drift in the same change.

## Repository map

| Path | Responsibility |
| --- | --- |
| `allstarr/Program.cs` | Application composition and middleware order |
| `allstarr/Controllers/` | Admin APIs and Jellyfin/Subsonic protocol surfaces |
| `allstarr/Providers/Contracts/` | Provider contracts, registration, and account selection |
| `allstarr/Providers/` | Built-in provider adapters and source settings |
| `allstarr/Core/Music/` | Search, provider streams, mixes, and catalog merges shared by both protocols |
| `allstarr/Core/Protocols/` | Provider gateway, per-protocol search adapters, and relay shaping |
| `allstarr/Core/Matching/` | Canonical identity, evidence, and match decisions |
| `allstarr/Core/Playlists/` | Playlist ingestion, projection, and synchronization |
| `allstarr/Core/Playback/` | Playback observations and client sessions |
| `allstarr/Core/ListeningHistory/` | Listening-history imports and retention |
| `allstarr/Core/AudioMuse/` | AudioMuse connection and mixes built from how songs sound |
| `allstarr/Core/Migrations/` | Library Import: moving a Spotify or Apple Music collection into Allstarr |
| `allstarr/Core/ClientApi/`, `allstarr/Core/ClientApiV2/` | Client contracts and resource readers |
| `allstarr/Core/Jobs/` | Durable jobs, schedules, restart recovery, and retries |
| `allstarr/Core/Storage/` | SQLite model, migrations, and backups |
| `allstarr/Providers/Extensions/` | Extension package lifecycle and permissions |
| `allstarr/Services/` | Shared services, backend adapters, and external gateways |
| `webui/` | Svelte 5/SvelteKit administration interface |
| `allstarr.Tests/` | .NET unit, integration, protocol, and migration coverage |
| `webui/tests/` | Browser behavior and responsive coverage |
| `tools/tests/` | Qualification, timing, and live smoke tools |
| `sidecars/apple-gateway/` | Bounded Apple/GAMDL compatibility gateway |
| `sidecars/session-verifier/` | Sign-in helper for extensions and Monochrome, on by default |
| `docs/` | User, operator, architecture, protocol, and extension documentation |

Please keep responsibilities modular: extend the existing owner instead of creating a second matching, routing, playlist, credential, cache, or background-work system.

## Product invariants

The rest of the code relies on these, so a change has to keep every one of them true:

- One deployment exposes either Jellyfin or Subsonic/OpenSubsonic, never both catch-all protocol surfaces.
- SQLite is the only durable database. Audio, artwork, cache payloads, backups, and the encryption key ring remain files.
- Original backend library files are read-only inputs. Only explicitly owned managed, cache, download, or kept paths may be written. Two exceptions: lyrics somebody approved or chose to have saved into a song's file, and one song an administrator replaces (`SongReplacements`), which keeps the original in the holding folder until an administrator deletes it.
- One deployment serves one household. A user is identified by the exact backend type, instance, and principal; administrator status comes from the backend.
- Provider accounts are Personal (one owner) or Shared (no owner). Administrative management never grants playback through another user's Personal account.
- Provider credentials are encrypted and resolved just in time for the exact user, account revision, capability, and credential purpose. Backend library access is checked separately for local items.
- Local backend objects pass through unchanged. A matched item uses the complete original backend object; a virtual item must be internally consistent and clearly external.
- Provider capabilities are interchangeable typed contracts. Built-ins and extensions meet at the same registry without letting extensions replace reserved built-in IDs.
- Stateful or retryable work uses the durable job system. Do not launch detached controller tasks for downloads, matching, playlist changes, scrobbling, imports, or extension lifecycle work.
- Optional providers and sidecars degrade their own capability when unavailable; they must not prevent core startup or native proxy use.
- Never expose secrets, tokens, cookies, signed media URLs, private identifiers, or raw provider payloads in logs, errors, fixtures, or documentation.
- Streaming and downloading are separate provider capabilities.
- Third-party extension packages are untrusted until verified.

## Change workflow

This is how I'd go about a change:

1. Define the user-visible or protocol-visible acceptance condition.
2. Trace the request through its existing controller, core owner, persistence boundary, adapter, and projection.
3. Fix the shared cause in that owner; avoid route-specific or provider-specific copies.
4. Add the smallest deterministic regression that would have caught the problem.
5. Run focused checks while iterating and the affected lane at the integration boundary.
6. Update the owning documentation when behavior, setup, architecture, permissions, or recovery changes.
7. Review the final diff for unrelated edits, generated output, credentials, and weakened assertions.

Preserve unrelated work in a dirty tree. Stage exact files only; never use `git add .`, destructive resets, or broad cleanup commands.

## Tests and fixtures

Every behavior change, bug fix, contract change and migration rule needs focused coverage. While you iterate, run the smallest tests that cover your change. Database tests create isolated temporary SQLite files, so you don't need an external database or an opt-in variable. CI runs seven regular shards and a separate release-critical job, and these filters pick out the two groups:

```bash
dotnet test allstarr.sln -c Release --filter "Lane!=ReleaseCritical"
dotnet test allstarr.sln -c Release --filter "Lane=ReleaseCritical"
```

Before you submit, check the Release build and formatting:

```bash
dotnet build allstarr.sln -c Release --no-restore -p:TreatWarningsAsErrors=true
dotnet format allstarr.sln --no-restore --verify-no-changes --verbosity minimal
```

A couple of handy focused examples:

```bash
dotnet test allstarr.Tests/allstarr.Tests.csproj -c Release --filter "FullyQualifiedName~Subsonic"
dotnet test allstarr.Tests/allstarr.Tests.csproj -c Release --filter "FullyQualifiedName~Storage"
```

Protocol changes need real response/request fixtures for the affected Jellyfin or Subsonic support-matrix row.
Provider and external-gateway tests use local fixtures, fake providers or mocked HTTP. Please don't add live
credentials or live provider calls to the automated suite. Apple gateway tests must not assume wrapper-v2 itself
implements the Allstarr search/download contract.

Migration, backup, restore and destructive behavior need an isolated, disposable data folder and exact ownership checks. If you touched Compose configuration, validate it with `docker compose ... config --quiet`. And never weaken discovery, assertions, isolation, compatibility, accessibility or security just to make a check pass.

## Code style and linting

The rules live in checked-in configuration, and CI runs the same checks, so a clean local run means a clean CI run.

- **C#:** [.editorconfig](.editorconfig) sets formatting, file-scoped namespaces, usings outside the namespace, explicit accessibility modifiers, readonly fields, type and member naming, unused-code checks (unused usings, private members and assignments), and code-analysis rules for real defects: culture-dependent formatting and comparison, forwarded cancellation tokens, `ValueTask` misuse, disposal, ignored results, constant log templates and weak cryptography. [Directory.Build.props](Directory.Build.props) makes every one of them a build error. Preferences the code doesn't follow consistently (`var`, braces, expression bodies) are left to the author.
- **WebUI:** ESLint ([webui/eslint.config.js](webui/eslint.config.js)) checks correctness: unused code, unhandled promises, Svelte reactivity and compile warnings (accessibility included), and `{@html}`. It also refuses a page that builds its own table, dialog, menu, fold, radio group or copy button instead of using the shared pieces. Prettier ([webui/prettier.config.js](webui/prettier.config.js)) owns layout and Tailwind class order.

To fix findings locally:

```bash
dotnet build allstarr.sln -c Release      # reports every C# rule
dotnet format allstarr.sln                # applies formatting and the fixes that have automatic code fixes
cd webui
npm run lint                              # ESLint; `npx eslint --fix .` applies its automatic fixes
npm run format                            # Prettier rewrites files in place; `npm run format:check` only reports
```

CI runs `npm run format:check`, so please run `npm run format` in `webui/` before you push a WebUI change.

Please fix the cause rather than silencing a rule. When a finding is intended (a protocol that requires MD5, for example), suppress just that one occurrence with a justification: `[SuppressMessage(..., Justification = "...")]` in C#, or `// eslint-disable-next-line rule-name -- reason` in the WebUI. If a rule should change for the whole project, change it only in the configuration file, with a comment saying why.

## WebUI

Follow [DESIGN.md](DESIGN.md). Reuse the existing Svelte, Bits UI, Tailwind, Lucide, and shared component system before adding a dependency or page-specific control. Keep the interface dense where comparison matters and explanatory where setup or empty state needs guidance.

The page map lives in `webui/src/routes/[...path]/+page.svelte` and the Settings categories in `webui/src/lib/components/SettingsView.svelte`. Sources owns Services (including **Add extension**) and Accounts. Library owns Playlists, Smart playlists, Matches, Cached, Kept, To library, Duplicates, Damaged, Lyrics and covers, Wanted and Move your music. For you owns mixes, New releases, Your taste, Recap, listening history and its imports. Settings is one list of categories grouped as You, Everyone and This server; source order lives in **Settings → Music sources**, and the AudioMuse connection in **Settings → Mixes and discovery**. When you move a setting, update `webui/src/lib/settings-search.ts` so **Find a setting** still finds it, and keep old addresses redirecting to the new page.

Run these checks from `webui/`:

```bash
npm run lint
npm run check
npm test
npm run build
npm run check:budgets
npm run test:e2e:existing-build
```

Run the browser checks after the production build, and keep the keyboard, responsive, light/dark, reduced-motion and no-overflow coverage for the flows you touched.

The shared pieces in `webui/src/lib/components/patterns/` and `ui/` have a component gallery: `npm run gallery` opens it at `http://localhost:5180/` (add `?section=notice`, say, for one section). It shows each piece with normal text, long text and nothing in it, at the page's width and in narrow boxes, and it isn't part of the dashboard's build. `tests/component-gallery.e2e.ts` checks it at desktop and phone widths in both themes for text that runs out of its box and for accessibility, and saves a screenshot of each section per width and theme in `webui/test-results/component-gallery/`. When you add a shared piece or a new state of one, add it to `webui/tests/gallery/Gallery.svelte`.

There's also a separate, read-only accessibility and consistency audit: run `npm run audit:ui -- --workers=1` after building. It uses the browser fixtures, blocks API writes and external requests, and writes measurements and annotated screenshots to `webui/test-results/ui-audit/`. Start with `report.md` for coverage, limitations and the most widespread findings; `report.json` has the individual measurements. Rare styles and wording differences are worth a look, not automatic failures. The audit isn't part of ordinary browser runs or CI.

## Provider extensions

Provider SDK packages live outside the core implementation boundary and must declare their hooks, scope, network access, and secret permissions. Please use the packaging and verification workflow documented in [docs/extensions/sdk-v1.md](docs/extensions/sdk-v1.md), and don't add an activation shortcut that bypasses the checksum, permission review or staged activation.

Also, don't bundle provider packages or auto-enroll users in an external registry.

## Documentation

When behavior changes, update the document that owns it. README and the user guide should stay useful to the people running Allstarr; detailed invariants belong in architecture, operation, protocol, extension or module documents. Use the project's direct, normal voice, the way you'd explain it to a friend. Exact statements beat promotional claims, and planned behavior stays out of user documentation.

Documentation ownership:

- `README.md`: what Allstarr is, installation, first run and the documentation map.
- `docs/user-guide.md`: dashboard and common workflows.
- `docs/operations/`: deployment and recovery procedures.
- `docs/architecture/`: durable boundaries and code ownership.
- `docs/extensions/`: public extension contract.
- `docs/api/`: versioned client API guides.
- `docs/contributing/`: maintainer procedures, such as the [release checklist](docs/contributing/release-checklist.md).
- Module README files: specialized code and tools beside their implementation.

Please don't commit local design-tool state, generated test reports, private deployment details, or duplicate working documents.

After renaming or removing files, check the local Markdown links. And never paste real secrets, signed URLs, account names, or private library paths into examples.

### Third-party notices

[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) lists every component Allstarr ships, with its license. When you add, remove or upgrade a NuGet or npm package, change a sidecar's `uv.lock`, a Dockerfile's base image or system packages, or a font, regenerate it and commit the result with your change:

```bash
tools/licenses/generate-notices.sh
```

It needs the .NET SDK, Node 22 or later and [uv](https://docs.astral.sh/uv/). Fonts, images, system packages, adapted code and services are listed by hand in `tools/licenses/curated.json`. A new dependency must have a license that can be distributed with GPL-3.0; the file's compatibility section shows any that can't.

## Pull requests

1. Fork the repository and create a focused branch from `dev`. Open the pull request against `dev`; `main` only takes version 2 fixes.
2. Make the change with tests and any required fixtures or migrations.
3. Run the focused tests and the full Release suite.
4. Check Compose configuration if deployment files changed.
5. Explain the user-visible behavior, compatibility risk, migration impact, and verification in the pull request.
6. Say whether AI tools helped, which ones and for what, and keep any co-author trailers they add to commits. AI-assisted contributions are welcome; I only ask that you disclose them.

Please keep commits small enough to review, with a [Conventional Commits](https://www.conventionalcommits.org) subject such as `fix(playlists): …` or `docs: …`. Follow the existing code patterns, use clear names and explicit failure paths, and avoid drive-by formatting in unrelated files. If your work changes a client-visible contract, provider permission, durable schema, filesystem boundary, or recovery procedure, call that out directly.

## Security and bug reports

For normal bugs and feature requests, please use the repository's issue templates, and leave out credentials and private logs. If you've found an exploitable secret, authentication, filesystem, package-verification or user-isolation problem, don't publish the sensitive reproduction details in a public issue; report it privately as described in [SECURITY.md](SECURITY.md) instead.
