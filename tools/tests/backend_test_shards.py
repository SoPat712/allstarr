#!/usr/bin/env python3
"""Split the regular .NET tests into CI shards of about the same running time.

A test class runs its tests one after another, and a shard runs two classes at a time (xunit.runner.json), so what
counts is the longest class on a shard as well as the sum. The largest classes are split by the first word of their
test names. backend_test_seconds.json holds the measured seconds of each piece; the pieces are dealt to the shards
longest first, each to the shard that is free first. The last shard also runs every test no piece names, so a new test class
runs without being listed here.

  backend_test_shards.py --shard 3 --total 7   # VSTest filter for shard 3
  backend_test_shards.py --plan --total 7      # estimated seconds and pieces for every shard
  backend_test_shards.py --update LOG...       # refresh the seconds from the GROUP lines in the logs of every shard
  backend_test_shards.py --self-test
"""

from __future__ import annotations

import argparse
import json
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
TESTS = ROOT / "allstarr.Tests"
SECONDS_FILE = Path(__file__).with_name("backend_test_seconds.json")
PARALLEL_CLASSES = 2
# A class at least this long is split by the first word of its test names; shorter pieces than the second number
# stay with the class.
SPLIT_FROM, SMALLEST_PIECE = 60.0, 1.5


def owner(piece: str) -> str:
    """The class a piece belongs to: 'Ns.Class.' and 'Ns.Class.Word_' both belong to 'Ns.Class.'."""
    return piece if piece.endswith(".") else piece.rsplit(".", 1)[0] + "."


def read_seconds(path: Path = SECONDS_FILE) -> tuple[dict[str, float], set[str]]:
    document = json.loads(path.read_text())
    return {name: float(value) for name, value in document["seconds"].items()}, set(document["alone"])


def plan(seconds: dict[str, float], alone: set[str], total: int) -> list[tuple[float, list[str]]]:
    """Longest piece first onto the worker that is free first; the estimate is a shard's busiest worker."""
    if total < 1:
        raise ValueError("total must be at least 1")
    shards: list[list[str]] = [[] for _ in range(total)]
    workers = [[0.0] * PARALLEL_CLASSES for _ in range(total)]
    # Pieces of one class wait for each other, so on one shard they share a worker.
    used: dict[tuple[int, str], int] = {}
    # Classes that run alone hold up both workers, so they go first.
    for piece in sorted(seconds, key=lambda name: (owner(name) not in alone, -seconds[name], name)):
        name, best = owner(piece), None
        for shard, loads in enumerate(workers):
            worker = used.get((shard, name), loads.index(min(loads)))
            end = max(loads) if name in alone else loads[worker]
            if best is None or (end, sum(loads)) < best[:2]:
                best = (end, sum(loads), shard, worker)
        end, _, shard, worker = best
        if name in alone:
            workers[shard] = [end + seconds[piece]] * PARALLEL_CLASSES
        else:
            workers[shard][worker] += seconds[piece]
            used[shard, name] = worker
        shards[shard].append(piece)
    return [(max(loads), sorted(pieces)) for loads, pieces in zip(workers, shards)]


def test_filter(shard: int, shards: list[list[str]]) -> str:
    if not 1 <= shard <= len(shards):
        raise ValueError(f"shard must be between 1 and {len(shards)}")
    mine = shards[shard - 1]
    others = [piece for index, pieces in enumerate(shards, 1) if index != shard for piece in pieces]
    predicates = ["(Lane!=ReleaseCritical)"]
    if shard < len(shards):
        if not mine:
            raise SystemExit(f"backend_test_shards.py: shard {shard} has no tests; use fewer shards")
        predicates.append("(" + "|".join(f"FullyQualifiedName~{piece}" for piece in mine) + ")")
        # 'Ns.Class.' also covers the pieces of that class that run elsewhere.
        others = [piece for piece in others if owner(piece) in mine and piece != owner(piece)]
    else:
        # Everything that isn't named on another shard. A piece here can lie inside a class another shard has.
        rescued = [piece for piece in mine if owner(piece) in others]
        named = "&".join(f"FullyQualifiedName!~{piece}" for piece in others)
        if rescued and named:
            inside = "|".join(f"FullyQualifiedName~{piece}" for piece in rescued)
            return f"{predicates[0]}&(({named})|({inside}))"
    if others:
        predicates.append("(" + "&".join(f"FullyQualifiedName!~{piece}" for piece in others) + ")")
    return "&".join(predicates)


def _classes_running_alone() -> set[str]:
    """Classes in a collection that switches parallel running off."""
    sources = [path.read_text(encoding="utf-8-sig") for path in TESTS.rglob("*.cs") if not {"obj", "bin"} & set(path.parts)]
    name = r'(?:nameof\((\w+)\)|"([^"]+)")'
    collections = {match[1] or match[2] for text in sources
                   for match in re.finditer(r"\[CollectionDefinition\(" + name + r",\s*DisableParallelization = true\)", text)}
    alone = set()
    for text in sources:
        space = re.search(r"^namespace ([\w.]+)", text, re.MULTILINE)
        for match in re.finditer(r"\[Collection\(" + name + r"\)\][^{;]*?\bclass (\w+)", text):
            if (match[1] or match[2]) in collections and space:
                alone.add(f"{space[1]}.{match[3]}.")
    return alone


def update(logs: list[Path], path: Path = SECONDS_FILE) -> None:
    classes: dict[str, float] = {}
    words: dict[str, float] = {}
    for log in logs:
        for name, value in re.findall(r"GROUP name=(\S+) seconds=([\d.]+)", log.read_text(errors="replace")):
            target = classes if name.endswith(".") else words
            target[name] = target.get(name, 0.0) + float(value)
    if not classes:
        raise SystemExit("backend_test_shards.py: the logs hold no GROUP lines")
    tests = set()
    for path_ in TESTS.rglob("*.cs"):
        if not {"obj", "bin"} & set(path_.parts):
            tests.update(re.findall(r"\bpublic (?:async )?(?:Task|void|ValueTask) (\w+)\(", path_.read_text(encoding="utf-8-sig")))
    seconds: dict[str, float] = {}
    for name, total in classes.items():
        pieces = {}
        if total >= SPLIT_FROM:
            for piece, value in words.items():
                if owner(piece) != name or value < SMALLEST_PIECE:
                    continue
                word = piece.rsplit(".", 1)[1]
                # 'Word_' names a group of tests, a whole name one test. A name that others begin with stays with the class.
                if any(test.startswith(word + "_") for test in tests):
                    pieces[piece + "_"] = value
                elif [test for test in tests if test.startswith(word)] == [word]:
                    pieces[piece] = value
        seconds[name] = max(total - sum(pieces.values()), 0.0)
        seconds.update(pieces)
    document = {
        "about": "Seconds of each .NET test class on a CI runner; the largest are split by the first word of their test "
        "names. Refresh with tools/tests/backend_test_shards.py --update <the log of every build-and-test shard>.",
        "alone": sorted(name for name in _classes_running_alone() if name in seconds),
        "seconds": {name: round(value, 1) for name, value in sorted(seconds.items())},
    }
    path.write_text(json.dumps(document, indent=2) + "\n")


def _matches(expression: str, name: str) -> bool:
    """Evaluates an emitted filter for one regular test, with VSTest's precedence (& before |)."""
    code = re.sub(r"\(Lane!=ReleaseCritical\)", "True", expression)
    code = re.sub(r"FullyQualifiedName(!?)~([\w.]+)", lambda term: f"({term[2]!r} {'not in' if term[1] else 'in'} name)", code)
    return bool(eval(code.replace("&", " and ").replace("|", " or "), {"__builtins__": {}}, {"name": name}))  # noqa: S307


def _self_test() -> None:
    seconds = {"A.Large.": 20.0, "A.Large.Search_": 90.0, "A.Large.Plays_": 80.0, "A.Alone.": 40.0, "A.Middle.": 50.0, "A.Small.": 5.0}
    assert owner("A.Large.Search_") == "A.Large." == owner("A.Large.")
    assert plan({"A.Large.": 20.0, "A.Large.Search_": 90.0, "A.Middle.": 50.0}, set(), 1)[0][0] == 110
    assert plan({"A.Middle.": 50.0, "A.Small.": 5.0, "A.Alone.": 40.0}, {"A.Alone."}, 1)[0][0] == 90
    current, alone = read_seconds()
    for measured, serial, total in ((seconds, {"A.Alone."}, 1), (seconds, {"A.Alone."}, 2), (seconds, {"A.Alone."}, 3),
                                    (current, alone, 7), (current, alone, 9)):
        shards = [pieces for _, pieces in plan(measured, serial, total)]
        assert shards == [pieces for _, pieces in plan(dict(reversed(list(measured.items()))), serial, total)], "the split must not depend on order"
        assert sorted(piece for pieces in shards for piece in pieces) == sorted(measured)
        filters = [test_filter(shard, shards) for shard in range(1, total + 1)]
        names = [piece + suffix for piece in measured for suffix in ("NewMethod", "Extra_Method")]
        names += [owner(piece) + "SomethingElse_Works" for piece in measured]
        names += ["allstarr.Tests.FutureTests.NewMethod", "Other.Namespace.NewTests.Method_works"]
        for name in names:
            runs = [shard for shard, expression in enumerate(filters, 1) if _matches(expression, name)]
            assert len(runs) == 1, f"{name} runs on shards {runs} of {total}"
        assert all(expression.startswith("(Lane!=ReleaseCritical)") for expression in filters)
    assert alone == {name for name in _classes_running_alone() if name in current}, "the list of classes that run alone is out of date"
    for call in (lambda: plan(seconds, set(), 0), lambda: test_filter(0, [["A."]]), lambda: test_filter(2, [["A."]])):
        try:
            call()
        except ValueError:
            pass
        else:
            raise AssertionError("invalid shard accepted")


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--shard", type=int)
    parser.add_argument("--total", type=int, default=7)
    parser.add_argument("--plan", action="store_true")
    parser.add_argument("--update", nargs="+", type=Path, metavar="LOG")
    parser.add_argument("--self-test", action="store_true")
    options = parser.parse_args()
    if options.self_test:
        _self_test()
        return 0
    if options.update:
        update(options.update)
        return 0
    seconds, alone = read_seconds()
    shards = plan(seconds, alone, options.total)
    if options.plan:
        for index, (load, pieces) in enumerate(shards, 1):
            print(f"shard {index}: {load:6.1f} s, {len(pieces)} pieces: {' '.join(pieces)}")
        return 0
    if options.shard is None or not 1 <= options.shard <= options.total:
        parser.error(f"--shard between 1 and {options.total}, --plan, --update or --self-test is required")
    print(test_filter(options.shard, [pieces for _, pieces in shards]))
    return 0


if __name__ == "__main__":
    sys.exit(main())
