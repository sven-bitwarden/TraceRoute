# Server change to SDK exports

"Given a server change, which SDK bindings need testing": TraceRoute's `--sdk` (or `--routes` with a server trace's
JSON) lists the exports of bitwarden/sdk-internal that can send a request to what the server trace selected. Scored in
two parts, both against labels made blind (`LABELLING.md`) at sdk-internal `ebe0a0590` (2026-12-09), one SDK commit
for every PR:

- **`map.tsv`**: each server route the SDK's code calls, with the exports that can call it (`-`: only code no export
  reaches). Two labellers, 82 generated API files plus the identity crate and hand-written requests;
  `labeller-notes.txt` keeps their comments (judgement calls: the encrypted migrator's wasm-only unlock handler, the
  attachment rollback's admin flag). 180 routes, 253 (route, export) pairs, 189 exports.
- **End to end**, per server PR (`score.py <suite> <sdk-out>`): the expected exports follow from the PR's server
  label and `map.tsv`: its routes' exports, every export of a host it selects whole (a startup entry), and the token
  endpoint's for an IdentityServer entry. The tool's side is its SDK output for its own server trace. So it scores
  the server trace and the SDK mapping together.

```sh
# the SDK at the labelled commit
git -C /tmp/sdk-bench checkout --detach ebe0a0590
# per PR, from a server benchmark's outputs
for j in /tmp/bench-out/pr-*.json; do trace-route --repo /tmp/sdk-bench --routes $j --json - > /tmp/sdk-out/$(basename $j); done
benchmark/sdk/server/score.py benchmark /tmp/sdk-out
```

## Results

Exports ok/missed/false. "Selected" is the mean share of the 189 exports a PR selects.

| Date | What | Mapping (180 routes) | End to end (250 tuning PRs) | Selected |
|---|---|---|---|---|
| 2026-12-11 | First score, tool 9381c08 (server outputs of db9df9f) | 246/7/33: recall 97%, precision 88% | 1385/3372/1241: recall 29%, precision 53% | 5% |
| 2026-12-11 | Hand-written requests are operations; a server trace's whole hosts and IdentityServer entries reach the SDK | 253/0/33: 100%, 88% | 4637/120/4253: 97%, 52% | 18% |
| 2026-12-11 | Server tool d8c7f53 (minimal-API routes, lambdas told apart; outputs of the d8c7f53 server run), now on all 400 tuning PRs (200 with expected exports) | 253/0/33: 100%, 88% | 6457/0/7749: 100%, 45% | 18% |
| 2026-12-11 | Same, holdout g, totals only (50 PRs, 23 with expected exports) | | 930/0/1492: 100%, 38% | 25% |

- Of the first score's 3,372 missed exports, 2,955 came from host-wide selections that never reached the SDK (only
  `endpoints` did), 100 from IdentityServer entries (the SDK sends `POST /connect/token` by hand), and 317 from routes.
- The 120 left were PAM's: the server maps PAM as minimal APIs, which the tool reported as their mapper method, without
  route templates, so they didn't reach the SDK's PAM clients. Minimal-API routes fixed them; on the 400 tuning PRs the
  last 11 misses came from handler lambdas of one mapper merged into one walk node (fixed in ae00d8f).
- The mapping's 33 false exports: the encrypted migrator's background run (labelled wasm-only, as its unlock handler
  is only registered there; the tool follows every `dyn` implementation), and an attachment rollback whose admin or
  non-admin delete depends on a literal flag.
- Precision follows the server's: a host the server trace selects whole selects every export of that host.
