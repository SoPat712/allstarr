#!/usr/bin/env bash
# Captures the website's dashboard pictures into website/assets/screens/.
#
# Builds the WebUI, serves the build locally and opens each page in Chromium with invented showcase data
# (website/tools/showcase-data.ts); no Allstarr server or account is involved. Run it from a checkout, either with
# Node 22+ and Playwright's Chromium installed, or inside the Playwright image:
#
#   docker run --rm --ipc=host -v "$PWD":/repo -w /repo mcr.microsoft.com/playwright:v1.62.0-noble \
#     website/tools/capture-screenshots.sh
#
# ALLSTARR_SHOT_SET=guide makes the user guide's pictures in docs/images/ instead, and =all makes both sets.
# ALLSTARR_SHOT_ONLY=home,for-you limits the run to some pictures; ALLSTARR_SHOT_SCALE sets the pixel density
# (default 2); ALLSTARR_SHOT_PNG=1 also keeps a PNG of each picture for review.
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
tools="$root/website/tools"

cd "$root/webui"
if [ ! -d node_modules ]; then npm ci --no-audit --no-fund --loglevel=error; fi

# The spec imports the WebUI's test fixtures and its Playwright, so it resolves packages from the WebUI's folder.
ln -sfn ../../webui/node_modules "$tools/node_modules"
trap 'rm -f "$tools/node_modules"' EXIT

npx playwright test -c "$tools/screenshots.config.ts" "$@"
