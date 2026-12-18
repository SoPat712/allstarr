"""Prints the license of every package installed in the running Python environment, one JSON object per line.

generate-notices.sh runs this inside a sidecar's temporary virtual environment, after installing that sidecar's
locked runtime dependencies into it, so the facts come from each package's own metadata and license file.
"""

import json
import re
from importlib import metadata

SKIP = {"pip", "setuptools", "wheel"}

# Trove classifiers and free-text License fields, mapped to SPDX identifiers.
NAMES = {
    "mit license": "MIT", "mit": "MIT", "apache software license": "Apache-2.0", "apache 2.0": "Apache-2.0",
    "apache license 2.0": "Apache-2.0", "apache license - version 2.0": "Apache-2.0", "apache-2.0": "Apache-2.0",
    "python software foundation license": "PSF-2.0", "psf-2.0": "PSF-2.0", "mpl-2.0": "MPL-2.0",
    "mozilla public license 2.0 (mpl 2.0)": "MPL-2.0", "3-clause bsd license": "BSD-3-Clause",
    "gnu general public license v3 (gplv3)": "GPL-3.0-only", "gnu general public license v2 or later (gplv2+)": "GPL-2.0-or-later",
    "public domain": "LicenseRef-Public-Domain", "bsd, public domain": "BSD-3-Clause AND LicenseRef-Public-Domain",
    "cc by-nc-nd 4.0": "CC-BY-NC-ND-4.0",
}
GENERIC = {"bsd license", "bsd", "gpl", "other/proprietary license", "osi approved"}


def license_text(dist) -> str:
    for name in dist.metadata.get_all("License-File") or ["LICENSE", "LICENSE.txt", "LICENSE.md", "COPYING"]:
        for path in (f"licenses/{name}", name):
            try:
                text = dist.read_text(path)
            except (FileNotFoundError, OSError):
                text = None
            if text:
                return text
    return ""


def from_text(text: str) -> str | None:
    head = text[:3000].lower()
    if "gnu affero general public license" in head:
        return "AGPL-3.0"
    if "redistribution and use in source and binary forms" in head:
        return "BSD-3-Clause" if "neither the name" in text.lower() else "BSD-2-Clause"
    if "permission is hereby granted, free of charge" in head:
        return "MIT"
    if "apache license" in head and "version 2.0" in head:
        return "Apache-2.0"
    return None


def normalize(value: str) -> str:
    return NAMES.get(value.strip().lower(), value.strip())


def license_of(dist) -> tuple[str, str]:
    meta = dist.metadata
    expression = (meta.get("License-Expression") or "").strip()
    if expression:
        return expression, "License-Expression"
    field = (meta.get("License") or "").strip()
    if field and "\n" not in field and len(field) < 80 and field.lower() not in GENERIC:
        return normalize(field), "License field"
    classifiers = [value.split("::")[-1].strip() for value in meta.get_all("Classifier") or [] if value.startswith("License ::")]
    specific = [normalize(value) for value in classifiers if value.lower() not in GENERIC]
    if specific:
        return " AND ".join(dict.fromkeys(specific)), "classifier"
    detected = from_text(license_text(dist)) or (from_text(field) if field else None)
    if detected:
        return detected, "license file"
    if classifiers:
        return " AND ".join(dict.fromkeys(classifiers)), "classifier"
    return "UNKNOWN", "none"


def url_of(meta, name: str) -> str:
    urls = {}
    for value in meta.get_all("Project-URL") or []:
        label, _, address = value.partition(",")
        urls[label.strip().lower()] = address.strip()
    for key in ("source", "source code", "repository", "code", "github", "homepage", "home"):
        if urls.get(key):
            return urls[key]
    home = (meta.get("Home-page") or "").strip()
    if home and home != "UNKNOWN":
        return home
    plain = [address for label, address in urls.items() if not re.search(r"change|issue|fund|tracker|donat", label)]
    return plain[0] if plain else f"https://pypi.org/project/{name}/"


rows = []
for dist in metadata.distributions():
    name = dist.metadata["Name"]
    if not name or re.sub(r"[-_.]+", "-", name.lower()) in SKIP:
        continue
    license_name, source = license_of(dist)
    rows.append({"name": name, "version": dist.version, "license": license_name, "licenseSource": source, "url": url_of(dist.metadata, name)})

for row in sorted(rows, key=lambda item: item["name"].lower()):
    print(json.dumps(row))
