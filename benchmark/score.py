#!/usr/bin/env python3
"""Scores TraceRoute's JSON output (pr-<n>.json) against the benchmark's expected ingress.

    score.py <suite-dir> <out-dir> [--details] [--tsv <file>]

A suite is a folder with prs.tsv and expected/: the benchmark folder itself (the tuning set) or holdout/. The holdout
only prints totals and refuses --details, so its failures can't steer a fix (see README).
--tsv writes one row per PR (see COLUMNS), with the tool version run.sh recorded in <out-dir>/tool-version, for
results/ and compare.py.

Routes are compared exactly ("VERB /template  [Host]"), except that a host either side runs whole covers its routes
(since 2026-12-14): an expected route in a host the tool runs whole ("hosts") counts as found, and a route the tool lists
in a host the expected file runs whole (a startup entry of that host) isn't a false one. CI runs them either way. Before,
a label that listed a host's startup and also wrote out its routes counted every one the tool didn't name as missed. For
the SDK suites (benchmark/sdk), the "routes" are exports ("Type.method  [wasm|uniffi]"), and "*  [binding]" is every
export of a binding, its host-wide form; the "*" isn't a false one when the expected file lists exports of that binding. Entry points, host-wide ones included, are compared as
"Class.Member  [kind, Host]", or as "Class.Member  [kind]" when the expected line names no host. A startup entry stands for
its host's whole suite, so any startup entry of the same host matches it, whatever the member. Quartz jobs aren't scored:
no endpoint runs one (LABELLING.md, 2026-12-11). An endpoint the tool marks deleted isn't scored either: CI runs nothing for
it, and labels don't list a route the PR deletes.
Minimal-API routes ("minimal-api VERB /template  [Host]") are routes like the others (since 2026-12-11, when the tool
started building them from handler lambdas); the "minimal API" column shows how many of them were found.
"untraced" counts what the tool couldn't account for; a PR with any would make CI widen its test selection.
"Silent misses" are missed routes CI would confidently skip (the PR doesn't widen), plus each expected startup entry's host the tool doesn't run whole. They
must stay at 0.
"Suite" is the share of the server's routes (routes.txt, every route at one recent commit, from `trace-route
--all-routes`) that CI would run: the routes listed plus every route of a host-wide host, or all of them when the PR
widens. Next to it, the share the expected file selects (its routes plus its startup entries' hosts). It's what the tool
saves: a selection that runs most of the suite saves little, however precise its routes are.
"ignored" counts where traces ended in dead code or migrations. "Needs" credits each methodology with the routes every
path to them takes it on (found / false): without it they wouldn't be there. With `--show-filtered-out` output,
"filtered out" counts the expected routes a narrowing cut (recall it costs) and the false ones it removed, by narrowing. A "# draw" comment line in prs.tsv starts a new
group, and each group gets its own totals. PRs without an expected file or an output are skipped.
"""
import json
import re
import sys
from collections import Counter
from datetime import date
from pathlib import Path

COLUMNS = ["pr", "group", "routes_ok", "routes_missed", "routes_false", "entries_ok", "entries_missed", "entries_extra",
           "silent_misses", "untraced", "ignored", "hosts_wide", "seconds", "suite", "suite_expected"]


def route(line):
    """ "VERB /template  [Host]" as ASP.NET matches it: a trailing slash in a template (`[HttpPost("access/")]`) doesn't count."""
    return re.sub(r"(?<=\S)/(?=  \[)", "", line)


def expected(path):
    routes, minimal, entries = set(), set(), set()
    for raw in path.read_text().splitlines():
        line = raw.split("#", 1)[0].rstrip()
        if not line:
            continue
        if line.startswith("minimal-api "):
            minimal.add(route(line[len("minimal-api "):]))
            routes.add(route(line[len("minimal-api "):]))
        elif line.startswith("entry "):
            if not QUARTZ.search(line):
                entries.add(line[len("entry "):])
        else:
            routes.add(route(line))
    return routes, minimal, entries


def actual(path):
    result = json.loads(path.read_text())
    if "exports" in result:  # the SDK's
        routes = {f"{e['name']}  [{e['binding']}]" for e in result["exports"]} | {f"*  [{h}]" for h in result["hosts"]}
        entries = {f"{e['name']}  [{e['kind']}]" for e in result["entryPoints"]}
        needs = {f"{e['name']}  [{e['binding']}]": e.get("needs", []) for e in result["exports"]}
        return routes, entries, result["untraced"], result.get("ignored", []), set(result["hosts"]), needs, {}
    routes = {route(f"{e['verb']} {e['template']}  [{e['host']}]") for e in result["endpoints"] if not e.get("deleted")}
    entries = {f"{e['name']}  [{e['kind']}, {e['host']}]" for e in result["hosts"] + result["entryPoints"] if e["kind"] != "Quartz job"}
    needs = {route(f"{e['verb']} {e['template']}  [{e['host']}]"): e.get("needs", []) for e in result["endpoints"]}
    cut = {route(f"{e['verb']} {e['template']}  [{e['host']}]"): e["filteredOutBy"] for e in (result.get("filteredOut") or {}).get("endpoints", [])}
    return routes, entries, result["untraced"], result.get("ignored", []), {e["host"] for e in result["hosts"]}, needs, cut


def inventory(bench):
    """Every route, by host, for the server suites; None for the SDK's."""
    for path in (bench / "routes.txt", bench.parent / "routes.txt" if bench.name == "holdout" else None):
        if path and path.exists():
            routes = [line for line in path.read_text().splitlines() if line.strip()]
            return len(routes), Counter(re.search(r"\[(\w+)\]$", line)[1] for line in routes)
    return None


def within(route, hosts):
    return route.endswith(tuple(f"[{h}]" for h in hosts))


def share(routes, hosts, widens, universe):
    """The share of the suite a selection runs: its routes, every route of its whole hosts, everything when it widens."""
    total, by_host = universe
    if widens:
        return 1.0
    others = {r for r in routes if not within(r, hosts)}
    return min(1.0, (len(others) + sum(by_host[h] for h in hosts)) / total)


STARTUP = re.compile(r"\[startup(?:, (\w+))?\]$")
QUARTZ = re.compile(r"\[Quartz job[,\]]")


def same_entry(expected, actual):
    """The same entry; for startup, the same host (any member: each runs the host's whole suite)."""
    if (e := STARTUP.search(expected)) and (a := STARTUP.search(actual)):
        return e[1] is None or e[1] == a[1]
    return expected == actual or ("," not in expected and expected == re.sub(r", [^\]]+\]$", "]", actual))


def ratio(n, d):
    return f"{100 * n / d:.0f}%" if d else "-"


def main():
    bench, out = Path(sys.argv[1]), Path(sys.argv[2])
    details = "--details" in sys.argv
    tsv = Path(sys.argv[sys.argv.index("--tsv") + 1]) if "--tsv" in sys.argv else None
    holdout = bench.resolve().name == "holdout"
    if holdout and details:
        sys.exit("The holdout only reports totals: fixing what it shows would make it one more tuning set.")
    universe = inventory(bench)
    groups = [["all", [0] * 7, 0, 0, [], [], []]]
    rows = []
    needs_ok, needs_false, cut_true, cut_false = Counter(), Counter(), Counter(), Counter()
    show = print if not holdout else (lambda *_: None)
    show(f"{'PR':>5}  {'routes ok/missed/false':>22}  {'precision':>9}  {'recall':>6}  {'entries ok/missed/extra':>23}  {'minimal API':>14}  {'untraced':>8}  {'ignored':>7}  {'suite':>11}  {'time':>5}")
    for line in (bench / "prs.tsv").read_text().splitlines():
        if line.startswith("# draw"):
            groups.append([line[2:].split(":")[0], [0] * 7, 0, 0, [], [], []])
        if line.startswith("#"):
            continue
        pr = line.split("\t")[0]
        if not (bench / "expected" / f"pr-{pr}.txt").exists() or not (out / f"pr-{pr}.json").exists():
            continue
        exp_routes, exp_minimal, exp_entries = expected(bench / "expected" / f"pr-{pr}.txt")
        act_routes, act_entries, untraced, ignored, host_wide, needs, cut = actual(out / f"pr-{pr}.json")
        seconds = (out / f"pr-{pr}.seconds").read_text().strip() if (out / f"pr-{pr}.seconds").exists() else "?"

        exp_whole = {m[1] for e in exp_entries if (m := re.search(r"\[startup, (\w+)\]$", e))}
        ok, missed, false = exp_routes & act_routes, exp_routes - act_routes, act_routes - exp_routes
        # A host either side runs whole covers its routes (since 2026-12-14).
        ok |= {r for r in missed if within(r, host_wide)}
        missed -= ok
        false = {r for r in false if not within(r, exp_whole)}
        if any(r.startswith("*  [") for r in act_routes):  # an SDK binding's every export
            false -= {f"*  [{h}]" for h in host_wide if any(r.endswith(f"[{h}]") for r in exp_routes)}
        for r in act_routes:
            (needs_ok if r in exp_routes else needs_false).update(needs.get(r, []))
        for r, narrowings in cut.items():
            (cut_true if r in exp_routes else cut_false).update(narrowings)
        e_ok = {e for e in exp_entries if any(same_entry(e, a) for a in act_entries)}
        e_missed = exp_entries - e_ok
        e_extra = {a for a in act_entries if not any(same_entry(e, a) for e in exp_entries)}
        minimal = f"{len(exp_minimal & act_routes)}/{len(exp_minimal)}" if exp_minimal else "-"
        suite = (share(act_routes, host_wide, bool(untraced), universe), share(exp_routes, exp_whole, False, universe)) if universe else None
        shown = f"{suite[0]:.0%} ({suite[1]:.0%})" if suite else "-"
        show(f"{pr:>5}  {f'{len(ok)}/{len(missed)}/{len(false)}':>22}  {ratio(len(ok), len(ok) + len(false)):>9}  "
              f"{ratio(len(ok), len(exp_routes)):>6}  {f'{len(e_ok)}/{len(e_missed)}/{len(e_extra)}':>23}  {minimal:>14}  {len(untraced):>8}  {len(ignored):>7}  {shown:>11}  {seconds:>4}s")
        silent = 0 if untraced else (len(missed)
                                     + len({m[1] or "" for e in e_missed if (m := STARTUP.search(e))}))
        rows.append([pr, groups[-1][0], len(ok), len(missed), len(false), len(e_ok), len(e_missed), len(e_extra), silent,
                     len(untraced), len(ignored), len(host_wide), seconds,
                     *((f"{suite[0]:.3f}", f"{suite[1]:.3f}") if suite else ("-", "-"))])
        for group in {id(g): g for g in (groups[0], groups[-1])}.values():
            for i, n in enumerate((len(ok), len(missed), len(false), len(e_ok), len(e_missed), len(e_extra), silent)):
                group[1][i] += n
            group[2], group[3] = group[2] + 1, group[3] + bool(untraced)
            if seconds != "?":
                group[4].append(int(seconds))
            if suite:
                group[5].append(suite[0])
                group[6].append(suite[1])
        if details:
            for label, items in (("missed", missed), ("false", false), ("missed entry", e_missed), ("extra entry", e_extra)):
                for item in sorted(items):
                    print(f"         {label}: {item}")
            for item in sorted(r for r in cut if r in exp_routes):
                print(f"         cut by {', '.join(cut[item])}: {item}")
            for kind, remarks in (("untraced", untraced), ("ignored", ignored)):
                for reason, n in sorted(Counter(u["reason"] for u in remarks).items()):
                    print(f"         {kind}: {n} x {reason}")

    if tsv:
        version = (out / "tool-version").read_text().strip() if (out / "tool-version").exists() else "unknown"
        tsv.write_text(f"# tool {version}, suite {'holdout' if holdout else 'tuning'}, scored {date.today()}\n"
                       + "\t".join(COLUMNS) + "\n" + "".join("\t".join(map(str, row)) + "\n" for row in rows))

    show()
    for name, (ok, missed, false, e_ok, e_missed, e_extra, silent), prs, widen, seconds, suites, ideal in groups[1:] + groups[:1]:
        if prs:
            slowest = f", slowest {max(seconds)} s, median {sorted(seconds)[len(seconds) // 2]} s" if seconds else ""
            suite = (f", suite run: mean {sum(suites) / len(suites):.0%} (expected {sum(ideal) / len(ideal):.0%}), "
                     f"median {sorted(suites)[len(suites) // 2]:.0%}, half or more on {sum(s >= 0.5 for s in suites)} of {prs} PRs (expected {sum(s >= 0.5 for s in ideal)})") if suites else ""
            print(f"{name}: routes {ok}/{missed}/{false} (precision {ratio(ok, ok + false)}, recall {ratio(ok, ok + missed)}), "
                  f"silent misses {silent}, entries {e_ok}/{e_missed}/{e_extra}, widen on {widen} of {prs} PRs{slowest}{suite}")
    if needs_ok or needs_false:
        print("needs (routes found/false): " + ", ".join(f"{m} {needs_ok[m]}/{needs_false[m]}" for m in sorted(needs_ok | needs_false, key=lambda m: -(needs_ok[m] + needs_false[m]))))
    if cut_true or cut_false:
        print("filtered out (expected routes cut/false routes removed): " + ", ".join(f"{m} {cut_true[m]}/{cut_false[m]}" for m in sorted(cut_true | cut_false)))


if __name__ == "__main__":
    main()
