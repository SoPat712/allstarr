# Working on Allstarr

Guidance for anyone, human or coding assistant, changing this repository. Human contributors should also read [CONTRIBUTING.md](CONTRIBUTING.md). Coding assistants: identify yourselves in the commits you make (see [Commits and privacy](#commits-and-privacy)).

## Local notes first

If `docs/notes/AGENTS.md` exists on your machine, read it before anything else: it holds the maintainer's local working notes and takes precedence over this file. The folder isn't part of the repository.

## Product goal

Allstarr is a self-hosted music gateway in front of a Jellyfin or Subsonic/OpenSubsonic backend. It preserves the listener's normal client while adding provider-neutral search, matching, playback, playlists, lyrics, scrobbling, history, and discovery.

Version 3 is the stable release, and people run it every day. Favor changes that make ordinary setup and daily use clearer, safer, faster, and easier to verify. Do not add speculative frameworks, duplicate owners, or edge-case machinery without a demonstrated user or protocol need.

## Start with the right source of truth

Read only what the task needs:

1. [README.md](README.md) for supported product behavior and installation.
2. [docs/README.md](docs/README.md) for the documentation map.
3. [docs/architecture/overview.md](docs/architecture/overview.md) before changing ownership or boundaries.
4. [DESIGN.md](DESIGN.md) before changing the WebUI.
5. [CONTRIBUTING.md](CONTRIBUTING.md) for validation and pull-request expectations.
6. The nearest operation, protocol, extension, or module document for the area being changed.

Running code, migrations, tests, and checked-in configuration are authoritative when documentation disagrees. Fix drift in the same change.

## Repository map

| Path | Responsibility |
| --- | --- |
| `allstarr/Program.cs` | Application composition and middleware order |
| `allstarr/Controllers/` | Admin APIs and Jellyfin/Subsonic protocol surfaces |
| `allstarr/Core/Protocols/` | Protocol adapters and the provider gateway behind them |
| `allstarr/Core/ClientApiV2/` | Allstarr's own client API for apps |
| `allstarr/Providers/Contracts/` | Provider contracts, registration, and capability routing |
| `allstarr/Core/Identity/` | Users, backend identity, and provider account selection |
| `allstarr/Core/Music/` | Search, provider streams, mixes, and catalog merges shared by both protocols |
| `allstarr/Core/Matching/` | Canonical identity, evidence, and match decisions |
| `allstarr/Core/Playlists/` | Playlist ingestion, projection, and synchronization |
| `allstarr/Core/Playback/` | Playback observations and client sessions |
| `allstarr/Core/ListeningHistory/`, `allstarr/Core/AudioMuse/` | Listening history and imports; the AudioMuse connection |
| `allstarr/Core/NewReleases/` | Followed artists and their new releases |
| `allstarr/Core/Jobs/` | Durable jobs, schedules, leases, retries, and outbox |
| `allstarr/Core/Storage/` | SQLite model, migrations, and backups |
| `allstarr/Providers/Extensions/` | Extension package lifecycle and permissions |
| `allstarr/Providers/`, `allstarr/Services/` | Built-in provider adapters and external gateways |
| `webui/` | Svelte 5/SvelteKit administration interface |
| `allstarr.Tests/` | .NET unit, integration, protocol, and migration coverage |
| `webui/tests/` | Browser behavior and responsive coverage |
| `tools/tests/` | Qualification, timing, and live smoke tools |
| `sidecars/` | Optional companion services (Apple gateway, sign-in helper) |
| `docs/` | User, operator, architecture, protocol, and extension documentation |

Keep responsibilities modular. Extend the existing owner instead of creating a second matching, routing, playlist, credential, cache, or background-work system.

## Product invariants

- One deployment exposes either Jellyfin or Subsonic/OpenSubsonic, never both catch-all protocol surfaces.
- SQLite is the only durable database. Audio, artwork, cache payloads, backups, and the encryption key ring remain files.
- Original backend library files are read-only inputs. Only explicitly owned managed, cache, download, or kept paths may be written. Two exceptions: lyrics somebody approved or chose to have saved into a song's file, and one song an administrator replaces (`SongReplacements`), which keeps the original in the holding folder until an administrator deletes it.
- One deployment serves one household. Users are keyed by backend type, instance, and principal; backend roles are authoritative. Provider accounts are Personal (one owner) or Shared (no owner).
- Provider credentials are encrypted and resolved only for the exact user, account revision, capability, and credential purpose. Backend library access is checked separately for local items.
- Local backend objects pass through unchanged. A matched item uses the complete original backend object, except that a library song filling a gap in another album carries that album's name, cover and place on its page; a virtual item must be internally consistent and clearly external.
- Provider capabilities are interchangeable typed contracts. Built-ins and extensions meet at the same registry without letting extensions replace reserved built-in IDs.
- Stateful or retryable work uses the durable job system. Do not launch detached controller tasks for downloads, matching, playlist changes, scrobbling, imports, or extension lifecycle work.
- Optional providers and sidecars degrade their own capability when unavailable; they must not prevent core startup or native proxy use.
- Never expose secrets, tokens, cookies, signed media URLs, private identifiers, or raw provider payloads in logs, errors, fixtures, or documentation.

## Change workflow

1. Define the user-visible or protocol-visible acceptance condition.
2. Trace the request through its existing controller, core owner, persistence boundary, adapter, and projection.
3. Fix the shared cause in that owner; avoid route-specific or provider-specific copies.
4. Add the smallest deterministic regression that would have caught the problem.
5. Run focused checks while iterating and the affected suite at the integration boundary.
6. Update the owning documentation when behavior, setup, architecture, permissions, or recovery changes.
7. Review the final diff for unrelated edits, generated output, credentials, and weakened assertions.

Preserve unrelated work in a dirty tree. Stage exact files only; never use `git add .`, destructive resets, or broad cleanup commands.

## Build, run and verify

Run Allstarr from your checkout with `./tools/develop.sh up`, which builds the current source with Docker Compose; `./tools/develop.sh mode release` switches back to published images. [CONTRIBUTING.md](CONTRIBUTING.md) covers the full development setup.

Use the smallest relevant checks first.

The build enforces the C# rules in `.editorconfig` (warnings are errors) and the WebUI has ESLint and Prettier; [CONTRIBUTING.md](CONTRIBUTING.md#code-style-and-linting) says what each checks and how to fix findings. Suppress a finding only for one justified occurrence.

### .NET

```bash
dotnet build allstarr.sln -c Release --no-restore -p:TreatWarningsAsErrors=true
dotnet test allstarr.Tests/allstarr.Tests.csproj -c Release --no-build --filter "FullyQualifiedName~AreaBeingChanged"
dotnet format allstarr.sln --no-restore --verify-no-changes --verbosity minimal
```

Filter by a test or class name; a filter that matches nothing passes silently, so check that the tests you meant actually ran. Integration tests use isolated real SQLite databases; no database environment variable is required. CI runs the regular tests (`Lane!=ReleaseCritical`) in seven shards and `Lane=ReleaseCritical` as a separate job.

### WebUI

```bash
cd webui
npm run lint
npm run check
npm test
npm run build
npm run check:budgets
npm run test:e2e:existing-build
```

Run browser checks after the production build when using `test:e2e:existing-build`. Preserve keyboard, responsive, light/dark, reduced-motion, and no-overflow coverage for touched flows.

### Deployment and protocol work

- Validate the affected Compose profile with `docker compose ... config --quiet`.
- Use fixtures and mocked providers in automated tests; never require live personal credentials.
- Protocol changes need request/response fixtures and the relevant qualification checks in `tools/tests/`.
- Migration, backup, restore, and destructive behavior require an isolated target and exact ownership checks.

Do not weaken discovery, assertions, isolation, compatibility, accessibility, or security to make a gate pass.

## Machine-specific settings

Nothing tied to one machine, person or server lives in the repository.

- A deployment's own settings live in the dashboard and in `.env` beside the Compose file, which git ignores.
- The live smoke, timing and load tools in `tools/tests/` read server addresses, tokens and ids from environment variables (`ALLSTARR_BASE`, `JELLYFIN_TOKEN`, `JELLYFIN_USER_ID` and similar). Keep yours in your shell or in `~/.config/allstarr/local.env`, never as defaults in a script.
- API keys never get default values in code; they come from settings or the environment.

## Commits and privacy

- Keep commits small. The subject follows [Conventional Commits](https://www.conventionalcommits.org): `type(scope): summary`, with the scope optional and the type one of `feat`, `fix`, `perf`, `refactor`, `docs`, `test`, `build`, `ci`, `chore` or `revert` (`fix(playlists): …`, `test: …`). Mark a breaking change with `!` after the type or scope. The body explains why the change is needed.
- Tests, fixtures and docs use invented people, accounts and ids, `example.com` or `.test` domains, and `192.0.2.x` or `198.51.100.x` addresses (a made-up private address only when the test is about private ranges). Real, released song and artist titles are fine.
- Never commit anything personal: real names, home-network addresses, server hostnames, account or user ids, device ids, keys, tokens, passwords, or real playlists and listening history. Copyright lines, credits a license requires and contributors' GitHub handles are fine.
- Write down the reason for a change in the commit body.
- Say when an AI tool helped. If a coding assistant wrote or co-wrote a commit, keep (or add) its co-author trailer, and say in the pull request which tools you used and for what. Maintainers want to know how a change was made; disclosing it never counts against a contribution.
- Don't commit assistant session notes, prompts or chat logs in code, comments or docs.
- Commit with UTC dates (`TZ=UTC git commit …`).

## WebUI rules

Follow [DESIGN.md](DESIGN.md). Reuse the existing Svelte, Bits UI, Tailwind, Lucide, and shared component system before adding a dependency or page-specific control. Keep the interface dense where comparison matters and explanatory where setup or empty state needs guidance.

Sources owns Services, Accounts (sign-ins people add) and Extensions. For you owns mixes, discovery, and listening history and its imports. Settings owns deployment and operator behavior, including the AudioMuse connection (Settings → Mixes and discovery) and the source order for search, downloads, streaming, playlists and lyrics (Settings → Music sources). Do not scatter the same configuration across these areas.

## Documentation rules

- `README.md` is the public product and installation entry point.
- `docs/user-guide.md` explains the dashboard and common workflows.
- `docs/operations/` owns deployment and recovery procedures.
- `docs/architecture/` owns durable boundaries and code ownership.
- `docs/extensions/` owns the public extension contract.
- Module README files stay beside specialized code or tools.

Describe shipped behavior, not aspirations. Prefer one canonical explanation and link to it instead of copying it. Do not commit local assistant state, prompts, session logs, design-tool state, private infrastructure details, generated reports, or credentials. A new public document under `docs/` must be inside one of the folders `.gitignore` lists as public, or be added to that list.
