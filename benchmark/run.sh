#!/usr/bin/env bash
# Runs TraceRoute over a suite's PRs and scores the results.
#   [JOBS=n] benchmark/run.sh <server-worktree | sdk-repo> [out-dir] [suite-dir]
# An SDK repo (sdk-internal, with benchmark/sdk or benchmark/sdk/holdout as the suite) needs no checkout: the tool
# reads both commits from git, and indexes the base once per commit into its cache (the first run's times are cold).
# The suite is the benchmark folder itself (the tuning set, the default) or benchmark/holdout. Per-PR scores go to
# <out-dir>/scores.tsv, tagged with the commit of TraceRoute's source that ran (with "-dirty" for uncommitted changes).
# Like CI, each PR is traced with its own commit checked out: the worktree is moved to the commit (detached, forced)
# and restored when project files changed, then `trace-route <commit>^ <commit>` runs. Only that run is timed. Use a
# dedicated worktree that contains the PRs' commits: it gets checked out over.
# JOBS=n splits the PRs over n checkouts run side by side: <server-worktree> and shared clones of it next to it
# (<server-worktree>-job2...), made on first use. Runs then compete for CPU, so their times are inflated: measure
# time with the default, JOBS=1.
# TRACE_ARGS="..." passes more options to every run, such as --show-filtered-out.
set -euo pipefail

server=$(cd "${1:?usage: [JOBS=n] run.sh <server-worktree> [out-dir] [suite-dir]}" && pwd)
here=$(cd "$(dirname "$0")" && pwd)
out=${2:-$(mktemp -d -t trace-route-bench)}
suite=$(cd "${3:-$here}" && pwd)
prs=$suite/prs.tsv
jobs=${JOBS:-1}
mkdir -p "$out"

# The last commit that changed the tool's source, "-dirty" when it has uncommitted changes.
src=$here/../src
echo "$(git -C "$src" log -1 --format=%h -- .)$(git -C "$src" diff --quiet HEAD -- . || echo -dirty)" > "$out/tool-version"
# Published like the tool package: precompiled (ReadyToRun) for this machine, which saves 1.5-3 s of JIT per PR.
dotnet publish "$here/../src/TraceRoute" -c Release --use-current-runtime -p:PublishReadyToRun=true -o "$out/tool" -v q -nologo > /dev/null
tool="$out/tool/TraceRoute"

# Traces the PRs (pr, sha lines) on stdin in one checkout, restoring only when project files changed since the last.
trace() {
  local worktree=$1 restored="" pr sha start
  while IFS=$'\t' read -r pr sha; do
    if [ ! -f "$worktree/Cargo.toml" ]; then
      git -C "$worktree" checkout -q -f --detach "$sha"
      # Older commits pin an SDK this machine may not have (8.0.100, rolling forward within 8.0 only); CI would install
      # it. Let the installed one load them instead: the next forced checkout undoes the edit.
      [ -f "$worktree/global.json" ] && python3 -c 'import json, sys; p = sys.argv[1]; j = json.load(open(p)); j.setdefault("sdk", {})["rollForward"] = "latestMajor"; json.dump(j, open(p, "w"), indent=2)' "$worktree/global.json"
      if [ -z "$restored" ] || ! git -C "$worktree" diff --quiet "$restored" "$sha" -- '*.csproj' '*.props' '*.targets' global.json NuGet.config; then
        dotnet restore "$worktree" -v q -nologo -p:NuGetAudit=false -p:RestoreUseStaticGraphEvaluation=true > /dev/null || echo "restore of $sha failed" >&2
      fi
      restored=$sha
    fi
    start=$(date +%s)
    "$tool" --repo "$worktree" -v ${TRACE_ARGS:-} --json "$out/pr-$pr.json" "$sha^" "$sha" > "$out/pr-$pr.stdout.txt" 2> "$out/pr-$pr.stderr.txt" || echo "PR $pr: exit $?" >&2
    echo "$(( $(date +%s) - start ))" > "$out/pr-$pr.seconds"
    echo "PR $pr: $(cat "$out/pr-$pr.seconds") s" >&2
  done
}

# In commit order, so consecutive PRs in a checkout rarely need another restore; job i takes every jobs-th PR.
order=$(grep -v '^#' "$prs" | while IFS=$'\t' read -r pr sha rest; do
  printf '%s\t%s\t%s\n' "$(git -C "$server" show -s --format=%ct "$sha")" "$pr" "$sha"
done | sort -n | cut -f2,3)

for job in $(seq 1 "$jobs"); do
  worktree=$server
  if [ "$job" -gt 1 ] && [ ! -f "$server/Cargo.toml" ]; then
    worktree=$server-job$job
    [ -d "$worktree" ] || git clone -q --shared --no-checkout "$server" "$worktree" # borrows its objects: every commit it has
  fi
  awk -v n="$jobs" -v j="$job" 'NR % n == j % n' <<< "$order" | trace "$worktree" &
done
wait

python3 "$here/score.py" "$suite" "$out" --tsv "$out/scores.tsv"
echo "Outputs in $out" >&2
