#!/usr/bin/env python3
"""Draws benchmark PRs from bitwarden/server's history, reproducibly.

    draw.py <server-repo> <since> <until> <count> <seed> [--exclude <prs.tsv>...]

Prints "pr<TAB>commit<TAB>title" lines for <count> PRs squash-merged to origin/main in [since, until), drawn with
random.seed(<seed>) from the eligible ones not in any --exclude file. Eligible: at least 15 changed lines of C# that
aren't blank or comments, outside tests and migrations; not an Aspire PR; and at most three PAM PRs per ten drawn.
"""
import random
import re
import subprocess
import sys
from pathlib import Path

SKIPPED = re.compile(r"(^|/)tests?/|Tests?/|\.Test|/Migrations/|DbScripts|(^|/)util/Migrator/")


def git(repo, *args):
    return subprocess.run(["git", "-C", repo, *args], check=True, capture_output=True, text=True).stdout


def code_lines(repo, commit):
    """Changed C# lines outside tests and migrations that aren't blank or comments."""
    n = 0
    skip = True
    for line in git(repo, "show", "--format=", "--unified=0", commit, "--", "*.cs").splitlines():
        if line.startswith("diff --git "):
            skip = bool(SKIPPED.search(line))  # both paths: a move out of tests still counts as test code
        elif line.startswith(("+++ ", "--- ")):
            continue
        elif line[:1] in "+-" and not skip:
            text = line[1:].strip()
            n += bool(text) and not text.startswith(("//", "/*", "*"))
    return n


def main():
    repo, since, until, count, seed = sys.argv[1], sys.argv[2], sys.argv[3], int(sys.argv[4]), int(sys.argv[5])
    files = sys.argv[sys.argv.index("--exclude") + 1:] if "--exclude" in sys.argv else []
    excluded = {line.split("\t")[0] for path in files for line in Path(path).read_text().splitlines() if line and not line.startswith("#")}
    log = git(repo, "log", "origin/main", "--first-parent", f"--since={since}", f"--until={until}", "--format=%H\t%s")
    candidates = []
    for commit, title in (line.split("\t", 1) for line in log.splitlines()):
        match = re.search(r"\(#(\d+)\)$", title)
        if match and match.group(1) not in excluded and "aspire" not in title.lower():
            candidates.append((match.group(1), commit[:10], title))
    candidates.sort(key=lambda c: int(c[0]))
    random.seed(seed)
    random.shuffle(candidates)
    drawn, pam = [], 0
    for pr, commit, title in candidates:
        if len(drawn) == count:
            break
        is_pam = "PAM" in title.upper()
        if is_pam and pam >= 3 * count // 10 or code_lines(repo, commit) < 15:
            continue
        pam += is_pam
        drawn.append((pr, commit, title[:80]))
    for row in drawn:
        print("\t".join(row))


if __name__ == "__main__":
    main()
