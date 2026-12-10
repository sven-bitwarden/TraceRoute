#!/usr/bin/env bash
# Runs TraceRoute over the benchmark PRs and scores the results.
#   [JOBS=n] benchmark/run.sh <server-worktree> [out-dir] [prs.tsv]
# Like CI, each PR is traced with its own commit checked out: the worktree is moved to the commit (detached, forced)
# and restored when project files changed, then `trace-route <commit>^ <commit>` runs. Only that run is timed. Use a
# dedicated worktree that contains the PRs' commits: it gets checked out over.
# JOBS=n splits the PRs over n checkouts run side by side: <server-worktree> and shared clones of it next to it
# (<server-worktree>-job2...), made on first use. Runs then compete for CPU, so their times are inflated: measure
# time with the default, JOBS=1.
set -euo pipefail

server=$(cd "${1:?usage: [JOBS=n] run.sh <server-worktree> [out-dir] [prs.tsv]}" && pwd)
here=$(cd "$(dirname "$0")" && pwd)
out=${2:-$(mktemp -d -t trace-route-bench)}
prs=${3:-$here/prs.tsv}
jobs=${JOBS:-1}
mkdir -p "$out"

dotnet build "$here/../src/TraceRoute" -c Release -v q -nologo > /dev/null
tool="$here/../src/TraceRoute/bin/Release/net10.0/TraceRoute"

# Traces the PRs (pr, sha lines) on stdin in one checkout, restoring only when project files changed since the last.
trace() {
  local worktree=$1 restored="" pr sha start
  while IFS=$'\t' read -r pr sha; do
    git -C "$worktree" checkout -q -f --detach "$sha"
    if [ -z "$restored" ] || ! git -C "$worktree" diff --quiet "$restored" "$sha" -- '*.csproj' '*.props' '*.targets' global.json NuGet.config; then
      dotnet restore "$worktree" -v q -nologo -p:NuGetAudit=false -p:RestoreUseStaticGraphEvaluation=true > /dev/null || echo "restore of $sha failed" >&2
    fi
    restored=$sha
    start=$(date +%s)
    "$tool" --repo "$worktree" -v --json "$out/pr-$pr.json" "$sha^" "$sha" > "$out/pr-$pr.stdout.txt" 2> "$out/pr-$pr.stderr.txt" || echo "PR $pr: exit $?" >&2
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
  if [ "$job" -gt 1 ]; then
    worktree=$server-job$job
    [ -d "$worktree" ] || git clone -q --shared --no-checkout "$server" "$worktree" # borrows its objects: every commit it has
  fi
  awk -v n="$jobs" -v j="$job" 'NR % n == j % n' <<< "$order" | trace "$worktree" &
done
wait

python3 "$here/score.py" "$here" "$out"
echo "Outputs in $out" >&2
