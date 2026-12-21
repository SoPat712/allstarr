#!/usr/bin/env python3
"""Split the WebUI browser spec files into CI shards of about the same running time.

Playwright's own --shard splits by test count, but one browser test can take twenty times as long as another, so
the shard that drew the slow specs ran close to its time limit while others finished in half the time. This
script sorts the spec files by their measured seconds (browser_test_seconds.json) and deals them to the shards
longest first, so every shard gets a similar share. A spec that has no measurement yet counts as a typical one.

  browser_test_shards.py --shard 3 --total 8   # spec paths for shard 3, one per line, relative to webui/
  browser_test_shards.py --plan --total 8      # estimated seconds and files for every shard
  browser_test_shards.py --update REPORT...    # refresh the seconds from Playwright JSON reports
  browser_test_shards.py --self-test
"""

from __future__ import annotations

import argparse
import json
import re
import statistics
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
WEBUI = ROOT / "webui"
SECONDS_FILE = Path(__file__).with_name("browser_test_seconds.json")
# Only runs on demand (UI_AUDIT=1); playwright.config.ts ignores it otherwise.
IGNORED = {"tests/ui-audit.e2e.ts"}


def spec_files(webui: Path = WEBUI) -> list[str]:
    return sorted(
        path.relative_to(webui).as_posix()
        for path in (webui / "tests").rglob("*.e2e.ts")
        if path.relative_to(webui).as_posix() not in IGNORED
    )


def read_seconds(path: Path = SECONDS_FILE) -> dict[str, float]:
    return {name: float(value) for name, value in json.loads(path.read_text())["seconds"].items()}


def plan(files: list[str], seconds: dict[str, float], total: int) -> list[tuple[float, list[str]]]:
    if total < 1:
        raise ValueError("total must be at least 1")
    known = [seconds[name] for name in files if name in seconds]
    typical = statistics.median(known) if known else 1.0
    weight = {name: seconds.get(name, typical) for name in files}
    shards: list[tuple[float, list[str]]] = [(0.0, []) for _ in range(total)]
    # Longest first onto the least-loaded shard; ties go to the lower shard and the earlier name.
    for name in sorted(files, key=lambda item: (-weight[item], item)):
        index = min(range(total), key=lambda shard: (shards[shard][0], shard))
        load, names = shards[index]
        shards[index] = (load + weight[name], names + [name])
    return [(load, sorted(names)) for load, names in shards]


def update(reports: list[Path], path: Path = SECONDS_FILE) -> None:
    totals: dict[str, float] = {}

    def walk(suite: dict, file: str | None) -> None:
        file = suite.get("file", file)
        for spec in suite.get("specs", []):
            for test in spec.get("tests", []):
                for result in test.get("results", []):
                    name = "tests/" + str(file)
                    totals[name] = totals.get(name, 0.0) + result.get("duration", 0) / 1000
        for child in suite.get("suites", []):
            walk(child, file)

    for report in reports:
        for suite in json.loads(report.read_text()).get("suites", []):
            walk(suite, None)
    if not totals:
        raise SystemExit("browser_test_shards.py: the reports hold no test results")
    document = {
        "about": "Seconds each browser spec file took on a CI runner, summed over its tests. "
        "Refresh with tools/tests/browser_test_shards.py --update <the Playwright JSON of every shard>.",
        "seconds": {name: round(value, 1) for name, value in sorted(totals.items())},
    }
    path.write_text(json.dumps(document, indent=2) + "\n")


def _self_test() -> None:
    files = [f"tests/{name}.e2e.ts" for name in "abcdefghij"]
    seconds = {"tests/a.e2e.ts": 100, "tests/b.e2e.ts": 60, "tests/c.e2e.ts": 50, "tests/d.e2e.ts": 10}
    first = plan(files, seconds, 3)
    assert first == plan(list(reversed(files)), seconds, 3), "the split must not depend on listing order"
    assigned = [name for _, names in first for name in names]
    assert sorted(assigned) == files, "every spec runs in exactly one shard"
    # Unmeasured specs count as the median measured one (55 s), so they are spread out, not piled on one shard.
    assert max(load for load, _ in first) - min(load for load, _ in first) <= 100
    assert plan(files, {}, 4) and all(names for _, names in plan(files, {}, 4))
    assert [names for _, names in plan(files[:2], seconds, 4)][2:] == [[], []]
    try:
        plan(files, seconds, 0)
    except ValueError:
        pass
    else:
        raise AssertionError("zero shards accepted")
    current = spec_files()
    assert current, "no browser specs found"
    read_seconds()
    # Playwright reads each path as a regular expression over absolute paths: one must never select another file.
    for name in current:
        pattern = re.compile(name)
        overlaps = [other for other in current if other != name and pattern.search("/work/webui/" + other)]
        assert not overlaps, f"{name} would also run {overlaps}"


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--shard", type=int)
    parser.add_argument("--total", type=int, default=8)
    parser.add_argument("--plan", action="store_true")
    parser.add_argument("--update", nargs="+", type=Path, metavar="REPORT")
    parser.add_argument("--self-test", action="store_true")
    options = parser.parse_args()
    if options.self_test:
        _self_test()
        return 0
    if options.update:
        update(options.update)
        return 0
    shards = plan(spec_files(), read_seconds(), options.total)
    if options.plan:
        measured = read_seconds()
        for index, (load, names) in enumerate(shards, 1):
            print(f"shard {index}: {load:6.1f} s, {len(names)} files: {' '.join(names)}")
        unmeasured = [name for name in spec_files() if name not in measured]
        if unmeasured:
            print(f"not yet measured, counted as typical: {' '.join(unmeasured)}")
        return 0
    if options.shard is None or not 1 <= options.shard <= options.total:
        parser.error(f"--shard between 1 and {options.total}, --plan, --update or --self-test is required")
    names = shards[options.shard - 1][1]
    if not names:
        raise SystemExit(f"browser_test_shards.py: shard {options.shard} has no specs; use fewer shards")
    print("\n".join(names))
    return 0


if __name__ == "__main__":
    sys.exit(main())
