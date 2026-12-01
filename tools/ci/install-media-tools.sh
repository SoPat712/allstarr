#!/usr/bin/env bash
set -euo pipefail

# Packages this runner image fetched before are kept in the workflow cache: they install without the Ubuntu
# mirror, which now and then crawls at a package every twenty seconds and outlasts every try below.
cache="${MEDIA_TOOLS_CACHE:-$HOME/.cache/media-tools}"
mkdir -p "$cache"
if compgen -G "$cache/*.deb" >/dev/null; then
  if sudo dpkg -i "$cache"/*.deb >/dev/null && command -v ffmpeg >/dev/null && command -v ffprobe >/dev/null; then
    ffmpeg -version
    ffprobe -version
    exit 0
  fi
  echo "The cached media packages did not install; fetching them again." >&2
  sudo dpkg --configure -a || true
  rm -f "$cache"/*.deb
fi

sudo python3 - /etc/apt <<'PY'
from pathlib import Path
import re
import sys

root = Path(sys.argv[1])
directory = root / "sources.list.d"
for path in [root / "sources.list", root / "apt-mirrors.txt", *directory.glob("*.list"), *directory.glob("*.sources")]:
    if not path.is_file():
        continue
    original = path.read_text()
    updated = re.sub(r"https?://azure\.archive\.ubuntu\.com/ubuntu", "https://archive.ubuntu.com/ubuntu", original)
    if updated != original:
        path.write_text(updated)
PY
# apt on a hosted runner now and then stalls without failing, and the step ran out its eight minutes. A try that
# does not finish in two minutes is stopped and made again.
apt_get() {
  local try
  for try in 1 2 3; do
    if sudo timeout --kill-after=10 120 apt-get -o APT::Keep-Downloaded-Packages=true -o Acquire::Retries=2 -o Acquire::http::Timeout=30 -o Acquire::https::Timeout=30 "$@"; then
      return 0
    fi
    echo "apt-get $1 did not finish (try $try of 3)" >&2
    sudo dpkg --configure -a || true
    sleep 5
  done
  return 1
}
apt_get update
{ ls /var/cache/apt/archives/*.deb 2>/dev/null || true; } | sort > "$cache/.before"
apt_get install -y --no-install-recommends ffmpeg
# Only what this install fetched is kept for the next run.
{ ls /var/cache/apt/archives/*.deb 2>/dev/null || true; } | sort | comm -13 "$cache/.before" - | xargs -r cp -t "$cache"/
rm -f "$cache/.before"
ffmpeg -version
ffprobe -version
