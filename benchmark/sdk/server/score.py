#!/usr/bin/env python3
"""Scores the SDK exports TraceRoute selects for server PRs: "given a server change, which bindings need testing".

    score.py <suite-dir> <sdk-out-dir> [--details]

<suite-dir> is a server suite (benchmark/ or benchmark/holdout/): its prs.tsv and expected/. <sdk-out-dir> holds one
pr-<n>.json per PR: the SDK JSON of `trace-route --sdk` (its "sdk" section) or of `--routes <server json>`.

A PR's expected exports come from its server label and map.tsv (route -> exports, labelled blind at one SDK commit):
- each expected route's exports (minimal-API routes too);
- a startup entry of a host (`[startup, Api]`): the host runs whole, so every export of any of its routes;
- an IdentityServer entry: the token endpoint, `POST /connect/token  [Identity]`.
Routes are matched as the tool matches them: verb, and template with parameter names, constraints and case dropped.
"""
import json
import re
import sys
from collections import defaultdict
from pathlib import Path


def key(route):
    m = re.match(r"^(?:minimal-api )?([A-Z]+) (\S+)\s+\[(\w+)\]", route.strip())
    return m and f"{m[3]} {m[1]} /{re.sub(r'{[^}]*}', '{}', m[2]).strip('/').lower()}"


def mapping():
    exports = defaultdict(set)
    for line in (Path(__file__).parent / "map.tsv").read_text().splitlines():
        if line and not line.startswith("#"):
            route, export = line.split("\t")
            exports[key(route)] |= set() if export == "-" else {export.strip()}
    return exports


def expected(label, exports):
    found = set()
    for line in label.read_text().splitlines():
        line = line.split("#")[0].strip()
        if line.startswith("entry "):
            kind, host = (re.search(r"\[([^,\]]+)(?:, (\w+))?\]$", line).groups() + (None,))[:2]
            if kind == "startup":
                found |= {e for k, es in exports.items() if k.startswith(f"{host} ") for e in es}
            elif kind == "IdentityServer":
                found |= exports[key("POST /connect/token  [Identity]")]
        elif (k := key(line)):
            found |= exports.get(k, set())
    return found


def actual(path):
    result = json.loads(path.read_text())
    result = result.get("sdk", result)
    return {f"{e['name']}  [{e['binding']}]" for e in result["exports"]}, set(result["hosts"])


def main():
    suite, out, details = Path(sys.argv[1]), Path(sys.argv[2]), "--details" in sys.argv
    exports = mapping()
    every = {e for es in exports.values() for e in es}
    totals, prs, affected, selected = [0, 0, 0], 0, 0, []
    for line in (suite / "prs.tsv").read_text().splitlines():
        if not line or line.startswith("#"):
            continue
        pr = line.split("\t")[0]
        if not (out / f"pr-{pr}.json").exists():
            print(f"{pr}: no output")
            continue
        exp = expected(suite / "expected" / f"pr-{pr}.txt", exports)
        act, hosts = actual(out / f"pr-{pr}.json")
        act = every if hosts else act & every | act  # a whole binding is every export
        ok, missed, false = exp & act, exp - act, act - exp
        for i, n in enumerate((len(ok), len(missed), len(false))):
            totals[i] += n
        prs += 1
        affected += bool(exp)
        selected.append(len(act & every) / len(every))
        if details and (missed or false):
            print(f"{pr}: ok {len(ok)}, missed {len(missed)}, false {len(false)}")
            for label, items in (("missed", missed), ("false", false)):
                for item in sorted(items):
                    print(f"    {label}  {item}")
    ok, missed, false = totals
    print(f"{prs} PRs, {affected} with expected exports: exports {ok}/{missed}/{false} (ok/missed/false), "
          f"recall {ok / max(1, ok + missed):.0%}, precision {ok / max(1, ok + false):.0%}, "
          f"exports selected: mean {sum(selected) / max(1, len(selected)):.0%} of {len(every)}")


if __name__ == "__main__":
    main()
