# Developer and maintenance tools

Scripts for building Allstarr from source, CI and releases, and maintaining bundled assets. Run them from the repository root. Nothing here is part of the published image; deployments use `allstarr.sh` and `docker-compose.yml` at the root instead.

| Path | Purpose and caller |
| --- | --- |
| `develop.sh` | Runs Allstarr from this checkout. `up` builds the current source with Docker Compose and starts it, `update` fast-forwards a clean tracked branch first, and `mode release` or `mode source` switches between published images and source builds. Saved optional profiles (`./allstarr.sh enable apple`) apply in both modes. See [source development](../docs/operations/deployment-profiles.md#source-development) and [CONTRIBUTING.md](../CONTRIBUTING.md). |
| `docker-compose.source.yml` | Compose override used by `develop.sh` in source mode: the `allstarr` service runs an `allstarr:development` image built from this checkout instead of the published one. The Apple gateway and sign-in helper already build from `sidecars/` through the main Compose file. |
| `tests/` | Offline checks run by CI, live qualification and smoke tools for a chosen test deployment, and the helper projects they use. See [tests/README.md](tests/README.md). |
| `ci/install-media-tools.sh` | Installs the pinned `ffmpeg` and `ffprobe` on Linux CI runners, reusing cached packages when the Ubuntu mirror is slow. |
| `create-release-manifest.sh` | Writes the release manifest JSON (version, commit, tag, and digests of migrations, Compose files, the Apple source lock and the WebUI package lock) to standard output. CI runs it after every check passes; `tests/test_release_manifest.py` checks it offline. |
| `apple-provider/prepare.sh` | Fetches the wrapper source pinned in `apple-provider/source-lock.json`, checks the tag resolves to the pinned commit, and adds the native libraries from a package you supply, into the git-ignored `.apple-provider/`. `./allstarr.sh` calls it; see [Apple download provider](../docs/operations/apple-download-provider.md). |
| `licenses/generate-notices.sh` | Regenerates [THIRD-PARTY-NOTICES.md](../THIRD-PARTY-NOTICES.md) from the NuGet, bundled npm and sidecar Python packages, plus the hand-kept entries in `licenses/curated.json`. Run it after changing a dependency. |
| `render-provider-covers.py` | Manual asset tool. Uses `rsvg-convert` from librsvg to regenerate the 600 px and 96 px square PNG covers (`<id>-cover.png`, `<id>-cover-96.png`) beside each provider SVG in `allstarr/wwwroot/images/providers/`, overwriting the existing covers. Run it after adding or changing a provider mark there. |

Live tools read server addresses, tokens and ids from environment variables. Keep yours in your shell or in `~/.config/allstarr/local.env`, never as defaults in a script.
