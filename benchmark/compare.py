#!/usr/bin/env python3
"""Compares two per-PR score files (score.py --tsv, kept in results/): which PRs moved, and how.

    compare.py <old.tsv> <new.tsv>

Prints each PR whose counts differ (old -> new), then the PRs only one file has. Seconds are left out: they vary run to
run and between serial and JOBS=n runs.
"""
import csv
import sys
from pathlib import Path


def rows(path):
    lines = [line for line in Path(path).read_text().splitlines() if not line.startswith("#")]
    return {row["pr"]: row for row in csv.DictReader(lines, delimiter="\t")}


def main():
    old, new = rows(sys.argv[1]), rows(sys.argv[2])
    columns = [c for c in next(iter(new.values())) if c in next(iter(old.values())) and c not in ("pr", "group", "seconds")]
    for pr in sorted(old.keys() & new.keys(), key=int):
        changes = [f"{c} {old[pr][c]} -> {new[pr][c]}" for c in columns if old[pr].get(c) != new[pr].get(c)]
        if changes:
            print(f"{pr:>5}  " + ", ".join(changes))
    for label, only in (("only in old", old.keys() - new.keys()), ("only in new", new.keys() - old.keys())):
        if only:
            print(f"{label}: {' '.join(sorted(only, key=int))}")


if __name__ == "__main__":
    main()
