#!/usr/bin/env python3
"""Scores TraceRoute's JSON output (pr-<n>.json) against the benchmark's expected ingress.

    score.py <benchmark-dir> <out-dir> [--details]

Routes are compared exactly ("VERB /template  [Host]"). Entry points, host-wide ones included, are compared as
"Class.Member  [kind, Host]", or as "Class.Member  [kind]" when the expected line names no host.
Minimal-API routes can't be produced yet, so they're only counted, along with whether TraceRoute flagged the
method that maps them (a "minimal API" entry point).
"untraced" counts what the tool couldn't account for; a PR with any would make CI widen its test selection.
"Silent misses" are missed routes CI would confidently skip: the PR doesn't widen and the route's host isn't host-wide
(in "hosts", which runs the host's whole suite). They must stay at 0.
"ignored" counts where traces ended in dead code or migrations. A "# draw" comment line in prs.tsv starts a new
group, and each group gets its own totals. PRs without an expected file or an output are skipped.
"""
import json
import re
import sys
from collections import Counter
from pathlib import Path


def expected(path):
    routes, minimal, entries = set(), set(), set()
    for raw in path.read_text().splitlines():
        line = raw.split("#", 1)[0].rstrip()
        if not line:
            continue
        if line.startswith("minimal-api "):
            minimal.add(line[len("minimal-api "):])
        elif line.startswith("entry "):
            entries.add(line[len("entry "):])
        else:
            routes.add(line)
    return routes, minimal, entries


def actual(path):
    result = json.loads(path.read_text())
    routes = {f"{e['verb']} {e['template']}  [{e['host']}]" for e in result["endpoints"]}
    entries = {f"{e['name']}  [{e['kind']}, {e['host']}]" for e in result["hosts"] + result["entryPoints"]}
    return routes, entries, result["untraced"], result.get("ignored", []), {e["host"] for e in result["hosts"]}


def same_entry(expected, actual):
    return expected == actual or ("," not in expected and expected == re.sub(r", [^\]]+\]$", "]", actual))


def ratio(n, d):
    return f"{100 * n / d:.0f}%" if d else "-"


def main():
    bench, out = Path(sys.argv[1]), Path(sys.argv[2])
    details = "--details" in sys.argv
    groups = [["all", [0] * 7, 0, 0, []]]
    print(f"{'PR':>5}  {'routes ok/missed/false':>22}  {'precision':>9}  {'recall':>6}  {'entries ok/missed/extra':>23}  {'minimal API':>14}  {'untraced':>8}  {'ignored':>7}  {'time':>5}")
    for line in (bench / "prs.tsv").read_text().splitlines():
        if line.startswith("# draw"):
            groups.append([line[2:].split(":")[0], [0] * 7, 0, 0, []])
        if line.startswith("#"):
            continue
        pr = line.split("\t")[0]
        if not (bench / "expected" / f"pr-{pr}.txt").exists() or not (out / f"pr-{pr}.json").exists():
            continue
        exp_routes, exp_minimal, exp_entries = expected(bench / "expected" / f"pr-{pr}.txt")
        act_routes, act_entries, untraced, ignored, host_wide = actual(out / f"pr-{pr}.json")
        seconds = (out / f"pr-{pr}.seconds").read_text().strip() if (out / f"pr-{pr}.seconds").exists() else "?"

        ok, missed, false = exp_routes & act_routes, exp_routes - act_routes, act_routes - exp_routes
        e_ok = {e for e in exp_entries if any(same_entry(e, a) for a in act_entries)}
        e_missed = exp_entries - e_ok
        e_extra = {a for a in act_entries if not any(same_entry(e, a) for e in exp_entries)}
        flagged = any("[minimal API," in e for e in act_entries)
        minimal = f"{len(exp_minimal)} {'flagged' if flagged else 'unseen'}" if exp_minimal else "-"
        print(f"{pr:>5}  {f'{len(ok)}/{len(missed)}/{len(false)}':>22}  {ratio(len(ok), len(ok) + len(false)):>9}  "
              f"{ratio(len(ok), len(exp_routes)):>6}  {f'{len(e_ok)}/{len(e_missed)}/{len(e_extra)}':>23}  {minimal:>14}  {len(untraced):>8}  {len(ignored):>7}  {seconds:>4}s")
        for group in {id(g): g for g in (groups[0], groups[-1])}.values():
            for i, n in enumerate((len(ok), len(missed), len(false), len(e_ok), len(e_missed), len(e_extra), 0 if untraced else sum(not r.endswith(tuple(f"[{h}]" for h in host_wide)) for r in missed))):
                group[1][i] += n
            group[2], group[3] = group[2] + 1, group[3] + bool(untraced)
            if seconds != "?":
                group[4].append(int(seconds))
        if details:
            for label, items in (("missed", missed), ("false", false), ("missed entry", e_missed), ("extra entry", e_extra)):
                for item in sorted(items):
                    print(f"         {label}: {item}")
            for kind, remarks in (("untraced", untraced), ("ignored", ignored)):
                for reason, n in sorted(Counter(u["reason"] for u in remarks).items()):
                    print(f"         {kind}: {n} x {reason}")

    print()
    for name, (ok, missed, false, e_ok, e_missed, e_extra, silent), prs, widen, seconds in groups[1:] + groups[:1]:
        if prs:
            slowest = f", slowest {max(seconds)} s, median {sorted(seconds)[len(seconds) // 2]} s" if seconds else ""
            print(f"{name}: routes {ok}/{missed}/{false} (precision {ratio(ok, ok + false)}, recall {ratio(ok, ok + missed)}), "
                  f"silent misses {silent}, entries {e_ok}/{e_missed}/{e_extra}, widen on {widen} of {prs} PRs{slowest}")


if __name__ == "__main__":
    main()
