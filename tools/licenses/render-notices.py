"""Writes THIRD-PARTY-NOTICES.md and the dashboard's Credits page (webui/src/lib/credits.json) from the package lists
generate-notices.sh collects and from curated.json.

.NET packages come from the restore's project.assets.json: every package that puts a runtime or native file into
the published application, with its license read from the package's own .nuspec. npm and Python packages arrive as
JSON lines from webui-bundled-packages.mjs and python-package-licenses.py.
"""

import argparse
import json
import xml.etree.ElementTree as ElementTree
from collections import Counter
from pathlib import Path

# Licenses whose code may be combined with and distributed under GPL-3.0. AGPL-3.0 may be combined with GPL-3.0
# code under section 13 of both licenses; the AGPL part keeps its own terms. Fonts under the OFL are separate
# works that the program uses, not code combined with it.
COMPATIBLE = {
    "MIT", "MIT-0", "MIT-CMU", "ISC", "BSD-2-Clause", "BSD-3-Clause", "Apache-2.0", "PSF-2.0", "MPL-2.0", "Zlib",
    "Unlicense", "CC0-1.0", "LicenseRef-Public-Domain", "LGPL-2.1-only", "LGPL-2.1-or-later", "LGPL-3.0-only",
    "LGPL-3.0-or-later", "GPL-2.0-or-later", "GPL-3.0", "GPL-3.0-only", "GPL-3.0-or-later", "AGPL-3.0",
    "AGPL-3.0-only", "AGPL-3.0-or-later", "OFL-1.1", "curl", "CC-BY-SA-4.0",
}
NOTES = {
    "AGPL-3.0": "AGPL-3.0 code may be combined with GPL-3.0 code (section 13 of both); the AGPL part keeps its terms.",
    "LGPL-2.1-only": "LGPL-2.1 code may be distributed under the GPL (LGPL-2.1 section 3).",
    "OFL-1.1": "Fonts under the OFL are separate works the program displays; the OFL does not apply to the program.",
    "Apache-2.0": "Apache-2.0 is compatible with GPL-3.0 (not with GPL-2.0-only).",
}
OWN_TERMS = "Its own terms"
SIDECARS = {"apple-gateway": "Apple gateway packages", "session-verifier": "Sign-in helper packages"}


def compatible(expression: str) -> bool:
    expression = expression.strip().strip("()")
    if " OR " in expression:
        return any(compatible(part) for part in expression.split(" OR "))
    if " AND " in expression:
        return all(compatible(part) for part in expression.split(" AND "))
    return expression in COMPATIBLE


def nuget_license(root: Path, package: str, version: str) -> tuple[str, str]:
    folder = root / package.lower() / version.lower()
    nuspec = next(folder.glob("*.nuspec"))
    xml = ElementTree.parse(nuspec).getroot()
    ns = {"n": xml.tag.split("}")[0].strip("{")} if xml.tag.startswith("{") else {}
    find = (lambda tag: xml.find(f".//n:{tag}", ns)) if ns else (lambda tag: xml.find(f".//{tag}"))
    url = (find("projectUrl").text or "").strip() if find("projectUrl") is not None else ""
    license_node = find("license")
    if license_node is not None and license_node.get("type") == "expression":
        return license_node.text.strip(), url
    if license_node is not None and license_node.get("type") == "file":
        text = (folder / license_node.text.strip()).read_text(errors="replace")
        if "Permission is hereby granted, free of charge" in text:
            return "MIT", url
        if "Apache License" in text and "Version 2.0" in text:
            return "Apache-2.0", url
        return f"See {license_node.text.strip()} in the package", url
    license_url = (find("licenseUrl").text or "").strip() if find("licenseUrl") is not None else ""
    return (f"See {license_url}" if license_url else "UNKNOWN"), url


def nuget_rows(assets_path: Path, root: Path) -> list[dict]:
    assets = json.loads(assets_path.read_text())
    framework = next(iter(assets["targets"]))
    direct = assets["project"]["frameworks"][next(iter(assets["project"]["frameworks"]))]["dependencies"]
    rows = []
    for key, entry in assets["targets"][framework].items():
        if entry.get("type") != "package":
            continue
        name, version = key.split("/")
        shipped = [path for group in ("runtime", "native", "runtimeTargets") for path in entry.get(group, {}) if not path.endswith("/_._")]
        if not shipped:
            continue  # analyzers, build props and meta-packages put nothing into the application
        license_name, url = nuget_license(root, name, version)
        requested = direct.get(name, {}).get("version")
        rows.append({"name": name, "version": version, "requested": requested, "license": license_name,
                     "url": url or f"https://www.nuget.org/packages/{name}/{version}"})
    return sorted(rows, key=lambda row: row["name"].lower())


def json_lines(path: Path) -> list[dict]:
    return [json.loads(line) for line in path.read_text().splitlines() if line.startswith("{")]


def cell(text: str) -> str:
    return str(text).replace("|", "\\|").replace("\n", " ")


def link(name: str, url: str) -> str:
    return f"[{cell(name)}]({url})" if url else cell(name)


def package_table(rows: list[dict], with_requested: bool = False) -> list[str]:
    lines = ["| Package | Version | License |", "| --- | --- | --- |"]
    for row in rows:
        version = row["version"] + (f" (asks `{row['requested']}`)" if with_requested and row.get("requested") and row["requested"].strip("[], )") != row["version"] else "")
        lines.append(f"| {link(row['name'], row['url'])} | {cell(version)} | {cell(row['license'])} |")
    return lines


def curated_table(rows: list[dict], version: bool = True) -> list[str]:
    if version:
        lines = ["| Component | Version | License | Where |", "| --- | --- | --- | --- |"]
        lines += [f"| {link(row['name'], row['url'])} | {cell(row['version'])} | {cell(row['license'])} | {cell(row['where'])} |" for row in rows]
    else:
        lines = ["| Project | License | What Allstarr uses |", "| --- | --- | --- |"]
        lines += [f"| {link(row['name'], row['url'])} | {cell(row['license'])} | {cell(row['where'])} |" for row in rows]
    return lines


def credits(curated: dict, nuget: list[dict], webui: list[dict], python: dict[str, list[dict]]) -> list[dict]:
    def rows(items: list[dict]) -> list[dict]:
        return [{key: row[source].replace("`", "") for key, source in
                 (("name", "name"), ("url", "url"), ("version", "version"), ("license", "license"), ("about", "where"))
                 if row.get(source) and row[source] not in ("-", OWN_TERMS)} for row in items]

    components = curated["fonts"] + curated["icons"] + curated["embedded"] + curated["images"] + curated["system"] + curated["builtByUser"]
    groups = [{"title": group["title"], "kind": "service", "items": rows(group["items"])} for group in curated["services"]]
    groups.append({"title": "Projects behind Allstarr", "kind": "project", "items": rows(curated["adapted"] + curated["projects"])})
    groups.append({"title": "Fonts, images and system software", "kind": "software", "items": rows(components)})
    groups.append({"title": "Server packages", "kind": "software", "items": rows(nuget)})
    groups.append({"title": "Dashboard packages", "kind": "software", "items": rows(webui)})
    groups += [{"title": SIDECARS.get(label, label), "kind": "software", "items": rows(items)} for label, items in python.items()]
    return groups


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--assets", type=Path, required=True)
    parser.add_argument("--nuget-root", type=Path, required=True)
    parser.add_argument("--webui", type=Path, required=True)
    parser.add_argument("--webui-manifest", type=Path, required=True)
    parser.add_argument("--python", action="append", default=[], help="label=path to a JSON lines file")
    parser.add_argument("--curated", type=Path, required=True)
    parser.add_argument("--out", type=Path, required=True)
    parser.add_argument("--credits", type=Path, required=True)
    args = parser.parse_args()

    curated = json.loads(args.curated.read_text())
    nuget = nuget_rows(args.assets, args.nuget_root)
    webui = json_lines(args.webui)
    manifest = json.loads(args.webui_manifest.read_text())
    ranges = {**manifest.get("devDependencies", {}), **manifest.get("dependencies", {})}
    for row in webui:
        row["requested"] = ranges.get(row["name"])
    python = {label: json_lines(Path(path)) for label, path in (item.split("=", 1) for item in args.python)}

    # Every package and every curated component with a license, counted once per name and version.
    counted = {}
    groups = [("nuget", nuget), ("npm", webui)] + [(label, rows) for label, rows in python.items()]
    for label, rows in groups:
        for row in rows:
            counted[(label, row["name"], row["version"])] = row["license"]
    for section in ("fonts", "embedded"):
        for row in curated[section]:
            counted[("curated", row["name"], row["version"])] = row["license"]
    counts = Counter(counted.values())
    flagged = [(label, name, version, value) for (label, name, version), value in counted.items() if not compatible(value)]
    system_flags = [row for row in curated["system"] if not compatible(row["license"].replace(" AND others", ""))]

    out = []
    w = out.append
    w("# Third-party notices")
    w("")
    w("Allstarr is licensed under the [GNU General Public License v3.0](LICENSE). It is built on, and ships with, the")
    w("third-party components listed here, each under its own license. The lists of packages are generated from the")
    w("packages themselves by [`tools/licenses/generate-notices.sh`](tools/licenses/generate-notices.sh); don't edit")
    w("them by hand. Each package's full license text and copyright notice is inside the package, at the address listed.")
    w("")
    w("Allstarr's own image holds the .NET packages, the dashboard bundle, the fonts and the system packages of its base")
    w("image. The `session-verifier` image is published beside it, with Debian's Chromium and the Python packages listed for")
    w("it. The `apple-gateway` image is only ever built on your machine, from `sidecars/`.")
    w("Code that Allstarr adapted from other projects is described, with its notices, in the")
    w("[reference ledger](docs/architecture/reference-projects.md).")
    w("")
    w("## Licenses at a glance")
    w("")
    w("Packages, fonts and embedded components, counted once each:")
    w("")
    w("| License | Count |")
    w("| --- | --- |")
    for value, count in sorted(counts.items(), key=lambda item: (-item[1], item[0])):
        w(f"| {cell(value)} | {count} |")
    w("")
    w("### Compatibility with GPL-3.0")
    w("")
    if not flagged and not system_flags:
        w("Every listed license allows distribution together with GPL-3.0 code.")
    else:
        w("Every listed license allows distribution together with GPL-3.0 code, except:")
        w("")
        for label, name, version, value in sorted(flagged):
            where = {"nuget": "Allstarr image", "npm": "dashboard bundle", "curated": "Allstarr image"}.get(label, f"`{label}` image")
            note = curated.get("flagNotes", {}).get(name)
            w(f"- **{name} {version}** ({where}): {value}." + (f" {note}." if note else ""))
        for row in system_flags:
            w(f"- **{row['name']}** ({row['where']}): {row['license']}.")
    w("")
    w("Notes on the others:")
    w("")
    for value, note in NOTES.items():
        if value in counts:
            w(f"- {note}")
    w("")
    w("## .NET packages")
    w("")
    w("Every NuGet package that puts a library into the published application, including packages that other packages")
    w("bring in, at the version restored for `allstarr/allstarr.csproj`. The Roslyn, MSBuild and composition packages")
    w("come with Entity Framework Core's design-time package, which the project copies into its output.")
    w("")
    out.extend(package_table(nuget, with_requested=True))
    w("")
    w("## Dashboard packages")
    w("")
    w("npm packages whose code is in the dashboard's production bundle, read from the build's source maps, at the")
    w("version `webui/package-lock.json` installs; \"asks\" is the range in `webui/package.json`. Build tools such as")
    w("Vite, TypeScript and the test runners are not shipped and are not listed.")
    w("")
    out.extend(package_table(webui, with_requested=True))
    w("")
    w("## Fonts and icons")
    w("")
    out.extend(curated_table(curated["fonts"] + curated["icons"]))
    w("")
    w("## Embedded components")
    w("")
    w("Code that arrives inside the packages above or the base image and carries its own license.")
    w("")
    out.extend(curated_table(curated["embedded"]))
    w("")
    w("## Container images and system packages")
    w("")
    out.extend(curated_table(curated["images"]))
    w("")
    w("System packages installed in the images by their Dockerfiles, at the version the base image's distribution")
    w("provides when the image is built:")
    w("")
    out.extend(curated_table(curated["system"]))
    w("")
    for label, rows in python.items():
        w(f"## {label} sidecar")
        w("")
        w(f"Python packages installed from `sidecars/{label}/uv.lock` (runtime dependencies only), read from each")
        w("package's metadata and license file.")
        w("")
        out.extend(package_table(rows))
        w("")
    w("## Built on your machine")
    w("")
    w("Components that an optional extra downloads and builds on your own machine. Allstarr doesn't distribute them.")
    w("")
    out.extend(curated_table(curated["builtByUser"]))
    w("")
    w("## Adapted source code")
    w("")
    w("Allstarr contains code adapted from these projects. The files, revisions, changes and the upstream copyright")
    w("and license notices are in the [reference ledger](docs/architecture/reference-projects.md).")
    w("")
    out.extend(curated_table(curated["adapted"], version=False))
    w("")
    w("## Data and services")
    w("")
    w("Allstarr asks these services for data from your own server, under each service's terms. It doesn't include or")
    w("republish their data. Extensions you add bring their own services.")
    w("")
    for group in curated["services"]:
        w(f"### {group['title']}")
        w("")
        out.extend(curated_table(group["items"], version=False))
        w("")
    w("## Projects Allstarr builds on")
    w("")
    w("No code of these is in Allstarr, except octo-fiestarr's, which Allstarr began as.")
    w("")
    out.extend(curated_table(curated["projects"], version=False))
    w("")
    w("## Refreshing this file")
    w("")
    w("Run `tools/licenses/generate-notices.sh` from the repository root after changing a package, a lock file, a")
    w("Dockerfile's base image or system packages, or a font. Components the package managers can't list (fonts, images,")
    w("system packages, embedded code, adapted code and services) live in `tools/licenses/curated.json`.")
    args.out.write_text("\n".join(out).rstrip() + "\n")
    args.credits.write_text(json.dumps(credits(curated, nuget, webui, python), indent=2, ensure_ascii=False) + "\n")


if __name__ == "__main__":
    main()
