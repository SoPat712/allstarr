# Release checklist

Go through this checklist before you publish a release or update a deployment.

- Run the warnings-as-errors build, both .NET test lanes, formatting, Compose contracts, and WebUI lint, format, check, unit, build, budget, and browser checks.
- Exercise native and external playback, artwork, provider account tests, and a linked playlist on the candidate build.
- Verify migrations and backup restoration against an existing database. Preserve a matching database, encryption key ring, configuration, and previous image for rollback.
- Check the current [GAMDL release](https://github.com/glomatico/gamdl/releases/latest) against `sidecars/apple-gateway/pyproject.toml`. Qualify a changed pin with the frozen lock, gateway tests, actual CLI options, and the account-bound wrapper entrypoint. Record the date, version, and any failed qualification before release.
- Confirm optional Apple services remain disabled unless explicitly configured. Gateway API 2 is required for account-bound media; older gateways must be updated.
- Check extension revisions, signed sessions, and the upstream license/provenance ledger.

## Candidate and approval

Freeze the candidate at one commit and save its `tools/create-release-manifest.sh` output with the qualification results. Include the exact application version, container image digest, migration inputs and rollback image. Changes after qualification require a new candidate and the affected checks again.

The release owner must run the real version 2 to version 3 upgrade against a stopped copy of the existing installation before merging the release to `main` or publishing it. The automated upgrade fixture doesn't replace this check. Verify sign-in, native and provider playback, seeking, existing playlists, favorites and encrypted accounts. Keep the original installation and its matching backup available for rollback.

Before tagging, move the shipped entries from **Unreleased** in the [changelog](../../CHANGELOG.md) into a dated entry matching `allstarr/AppVersion.cs`. Describe the changes listeners and operators will notice, including any setup or compatibility changes.

## Tester release channel

The publication workflow requires a version tag matching the application version, such as `v3.0.0`. A successful release publishes the version image and its multi-platform digest. A plain `major.minor.patch` release then updates `ghcr.io/sopat712/allstarr:stable` from that verified digest. Branch builds, manual branch builds and preview tags do not move `stable`. The image health smoke test runs before publication, and the workflow verifies the stable alias after promotion.

For a test group, pin the announced version or digest in `.env`:

```dotenv
ALLSTARR_IMAGE=ghcr.io/sopat712/allstarr:<version>
```

Replace `<version>` with the published version. To keep the exact bytes, use `ghcr.io/sopat712/allstarr@sha256:<digest>` instead. `stable` follows later releases; an exact version or digest keeps a group on its chosen build. Before the first plain-version release, use an explicitly published preview version rather than assuming the `stable` alias exists.

### What a release publishes

`docker-compose.yml` names two images, Allstarr and its sign-in helper, and both carry Allstarr's version. A tag's run of the publication workflow builds both, so the Compose file of a release can only name images that release published. There's no separate helper version to bump: when the helper didn't change, the new tag shares its layers with the last one. When you change the application version, change both image names in `docker-compose.yml` and the one in `.env.example` too; the Compose contract tests fail until they match. Raise `PREVIOUS_IMAGE` in `tools/tests/v2_image_upgrade.sh` to the newest public version 3 release, so CI tests updating from that one.

The two `docker-compose.new-*.yml` files name Jellyfin's and Navidrome's own images, each with its version and digest. They don't follow Allstarr's version: raise one when you've tried Allstarr with the newer media server. Nobody who already installed gets it by updating, which is on purpose.

Installing and updating mean downloading that one file, so publish in this order:

1. Push the tag and create its GitHub release.
2. Wait for the publication workflow. Its last job, `release-files`, checks that both images can be pulled for amd64 and arm64 without signing in, then attaches `docker-compose.yml`, `example.env` and the two `docker-compose.new-*.yml` files for [people without a media server](../operations/deployment-profiles.md#start-from-nothing) to the release. If the release doesn't exist yet, the job waits half an hour for it and then fails; create it and re-run the job.
3. Move the `beta` branch to the release commit. People following the newest beta download the Compose file from that branch, so moving it earlier hands people a file whose images don't exist yet.

GitHub creates every new package as private, and the workflow can't change that. Before the first release with a new image, run the publication workflow by hand from `dev`, which publishes that image under the `dev` tag, and make the package public in its settings on GitHub.

The README, [deployment](../operations/deployment-profiles.md#install) (the links under Start from nothing too) and the website download from `releases/latest/download/`, which follows the newest release that isn't a pre-release. A pre-release never moves it.

Keep existing version tags fixed. If something needs correcting, publish another version. Announce the version, short changelog and any required setup together, then verify one tester's sign-in, playback and seek before inviting the rest of the group.

## GAMDL qualification record

On 2026-10-08, [GAMDL 3.9.1](https://github.com/glomatico/gamdl/releases/tag/3.9.1) was the current stable release, published 2026-09-22. The gateway pin was updated from 3.8.2. All 83 gateway and account-binding fixtures and 15 actual CLI parser cases passed; the Docker-pinned uv version accepted the lock and a frozen install. Its Linux wheels support the gateway's Python 3.12 Bookworm image on x64 and ARM64. To be clear, these offline checks aren't a live Apple subscription or wrapper playback test.

On 2026-12-25, [GAMDL 5.0](https://github.com/glomatico/gamdl/releases) was the current release. Version 3.0.0 stays on 3.9.1: 5.0 changes the command line and the sign-in the gateway is built around, so it gets its own qualification after 3.0.0 instead of a late change before it.

The gateway additionally tests its account-bound entrypoint because upstream wrapper mode does not use `--cookies-path`. Selected-account and wrapper-account identities must match before wrapper-backed media can run. The selected account remains the catalog and personal-library API owner.
