# Blind labelling brief: which SDK exports call a server route?

You are producing ground truth for TraceRoute's server-to-SDK mode: given the bitwarden/server routes a server change
affects, it lists the functions bitwarden/sdk-internal exports to the clients that can send a request to one of those
routes, so client e2e tests for those exports get run. Missing an export is the costly error; an extra one only
wastes test time. Be exhaustive about recall, honest about precision.

Read first, fully: /Users/sven/source/ThePit/projects/TraceRoute/benchmark/sdk/LABELLING.md, sections "What counts as
an export" (and its line format) and "What to follow" (how to trace backwards from code to exports: calls, trait
dispatch, closures, implicit calls, UniFFI wrappers that call the crates' clients...). Those rules apply here. Ignore
its file format for PRs; yours is below.

## Blind rules (strict)
- Do NOT run TraceRoute or read its source (/Users/sven/source/ThePit/projects/TraceRoute/src), its output
  (/tmp/sdk-bench*, /tmp/bench*, /tmp/tr*, benchmark/results), benchmark/sdk/holdout, or the other labeller's folder
  under /tmp/label-sdkmap.
- The SDK repository is /tmp/sdk-label, READ-ONLY (git show / git grep / git log only; no checkout, no build). Use
  commit ebe0a0590 for everything: `git -C /tmp/sdk-label grep -n -w '<name>' ebe0a0590 -- crates bitwarden_license`,
  `git -C /tmp/sdk-label show ebe0a0590:<path>`. Ignore test code (see the SDK brief).

## Your task
Your folder holds files.txt: generated API client files under crates/bitwarden-api-api/src/apis/ (OpenAPI Generator
output; each trait method carries a `/// VERB /template` doc comment naming the server route it calls). For every
trait method in your files, find out whether non-test, non-generated SDK code calls it (typically
`client.internal.get_api_configurations().api_client.folders_api().get(...)`, or through mocks/wrappers; follow
however the API client reaches the call), and trace those callers back to exports.

Labeller "b" ALSO covers: crates/bitwarden-api-identity (all its apis files), and hand-written HTTP requests to the
Bitwarden server outside the generated crates (e.g. `format!("{}/connect/token", identity_config.base_path)`; give
these as `POST /connect/token  [Identity]` or the matching route). Ignore requests to third parties (username
forwarders, HIBP, 1Password, file-storage upload URLs the server hands out).

## Output: /tmp/label-sdkmap/<your folder>/map.txt
One line per (route, export), tab-separated:
`VERB /template  [Host]<TAB>Type.method  [wasm]`
- Route: the doc comment's verb and template exactly as written, Host `Api` (bitwarden-api-api) or `Identity`.
- Export: as in the SDK brief (`Type.method  [wasm]`, `function  [uniffi]`).
- A route whose method is called only by tests, by nothing, or by code no export reaches: one line
  `VERB /template  [Host]<TAB>-` only if some non-generated code references it (so we know you looked); skip routes
  nothing outside the generated crate mentions.
- `#` comment lines anywhere for notes (e.g. `# FoldersApi::get: called from sync -> SyncClient.sync`). Note any
  route you're unsure about.
Write the file incrementally (append as you finish each API file) so nothing is lost if you run out of context.
When done, reply with: number of routes called, number of (route, export) lines, and anything you're unsure about.
