#!/usr/bin/env bash
# Regenerates THIRD-PARTY-NOTICES.md and the dashboard's Credits page from the packages Allstarr ships.
#
#   tools/licenses/generate-notices.sh
#
# Needs the .NET SDK, Node 22+ and uv (https://docs.astral.sh/uv/). It restores the application's NuGet packages,
# builds the dashboard once to see which npm packages its bundle holds, and installs each sidecar's locked Python
# runtime dependencies into a throwaway virtual environment to read their metadata. Nothing is installed globally,
# and only THIRD-PARTY-NOTICES.md and webui/src/lib/credits.json change in the checkout. Fonts, images, system packages, embedded and adapted code
# and services come from tools/licenses/curated.json.
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
here="$root/tools/licenses"
work="$(mktemp -d "${TMPDIR:-/tmp}/allstarr-notices.XXXXXX")"
trap 'rm -rf "$work"' EXIT

for tool in dotnet node npm uv python3; do
  command -v "$tool" >/dev/null || { echo "generate-notices: $tool is needed" >&2; exit 1; }
done

echo "Restoring .NET packages..." >&2
dotnet restore "$root/allstarr/allstarr.csproj" --verbosity quiet >&2
nuget_root="$(dotnet nuget locals global-packages --list | sed -E 's/^global-packages: //')"

echo "Building the dashboard to read its bundle..." >&2
(
  cd "$root/webui"
  if [ ! -d node_modules ]; then npm ci --no-audit --no-fund --loglevel=error >&2; fi
  node "$here/webui-bundled-packages.mjs" | grep '^{' > "$work/webui.jsonl"
)

python_args=()
for sidecar in "$root"/sidecars/*/; do
  name="$(basename "$sidecar")"
  [ -f "$sidecar/uv.lock" ] || continue
  echo "Reading the $name sidecar's Python packages..." >&2
  python_version="$(sed -nE 's/^FROM python:([0-9]+\.[0-9]+).*/\1/p' "$sidecar/Dockerfile" | head -1)"
  (cd "$sidecar" && uv export --frozen --no-dev --no-hashes --no-emit-project --quiet > "$work/$name.txt")
  uv venv --quiet --python "${python_version:-3.12}" "$work/venv-$name" >&2
  uv pip install --quiet --python "$work/venv-$name/bin/python" --no-deps -r "$work/$name.txt" >&2
  "$work/venv-$name/bin/python" -I "$here/python-package-licenses.py" > "$work/$name.jsonl"
  python_args+=(--python "$name=$work/$name.jsonl")
done

python3 -I "$here/render-notices.py" \
  --assets "$root/allstarr/obj/project.assets.json" \
  --nuget-root "$nuget_root" \
  --webui "$work/webui.jsonl" \
  --webui-manifest "$root/webui/package.json" \
  "${python_args[@]}" \
  --curated "$here/curated.json" \
  --out "$root/THIRD-PARTY-NOTICES.md" \
  --credits "$root/webui/src/lib/credits.json"
echo "Wrote THIRD-PARTY-NOTICES.md and webui/src/lib/credits.json" >&2
