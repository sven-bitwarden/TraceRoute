# Blind labelling brief: which SDK exports does an sdk-internal PR affect?

You are producing ground truth for a benchmark of TraceRoute's SDK mode. Given a change to bitwarden/sdk-internal (Rust),
it lists the functions the SDK exports to the clients, through wasm-bindgen (web, browser, desktop) or UniFFI (iOS,
Android), that can execute the changed code. Client e2e tests are then picked by those exports. Your labels are the
answer key. **Missing an export is the costly error:** a regression ships untested. An extra one only wastes test
time. Be exhaustive about recall, honest about precision.

## Blind rules (strict)

`<TraceRoute>` is the TraceRoute checkout (the repo root, or `projects/TraceRoute` inside ThePit).

- Do NOT run TraceRoute or read its source (`<TraceRoute>/src`), its output or scratch files
  (`/tmp/sdk-spike`, `/tmp/sdk-bench*`, `/tmp/tr-*`, `benchmark/results/`), `benchmark/sdk/holdout/`, or other
  labellers' files in the staging folder.
- You MAY read this brief and `<TraceRoute>/benchmark/README.md`.
- The repository is `/tmp/sdk-label`, READ-ONLY: no checkout, no switching, no worktrees, no builds, no edits. Each PR
  is one squash-merge commit `<sha>`; the code before it is `<sha>^`. Use git:
  - `git -C /tmp/sdk-label show <sha> --stat`, `git -C /tmp/sdk-label show <sha> -- <path>`
  - `git -C /tmp/sdk-label grep -n -w '<name>' <sha> -- 'crates' 'bitwarden_license'` (find callers at that commit)
  - `git -C /tmp/sdk-label show <sha>:<path>` (a file at that commit)

## What counts as an export (the entry points)

Public functions the bindings expose, as of `<sha>` (for removed code, `<sha>^`):
- **wasm**: `pub fn`s inside an `impl` block, and free `pub fn`s, marked with any of `#[wasm_bindgen]`,
  `#[wasm_bindgen(...)]`, `#[cfg_attr(feature = "wasm", wasm_bindgen)]` (any cfg), `#[bitwarden_ffi::wasm_export]`
  (or `#[wasm_export]`), including constructors (`#[wasm_bindgen(constructor)]`). Not exports: `extern "C"` blocks
  and `#[bitwarden_ffi::wasm_import]` (those are JavaScript functions Rust calls), `typescript_custom_section`
  constants, tests (`#[wasm_bindgen_test]`), and struct/enum declarations themselves (types, not functions).
- **uniffi**: `pub fn`s in an `impl` block, and free `pub fn`s, marked `#[uniffi::export]` or
  `#[uniffi::export(...)]` (also inside `cfg_attr`). Not exports: traits marked `#[uniffi::export(with_foreign)]` or
  `callback_interface` (Swift/Kotlin implement those; Rust calls them), records and enums themselves.

Line format, one per export: `Type.method  [wasm]` or `function  [wasm]`, likewise `[uniffi]`. Use the **Rust**
names (the `impl`'s type name and the `fn` name), not a `js_name`. Two spaces before `[`.

A changed or added export is itself affected: list it. An export that only calls into another export (UniFFI's
wrappers in `bitwarden-uniffi` call the crates' clients) is affected whenever the inner one is: list both.

`*  [wasm]` (or `*  [uniffi]`) means every export of that binding: use it only when the change reaches all of them in
effect (the binding crate's own build or init code, a proc macro that every export expands through, a dependency or
toolchain bump that changes how everything is compiled). A changed type used by many exports is not that: list them.

## What to follow

For each changed item in non-test code, trace every static path backwards to exports. Static over-approximation: an
export counts if *some* call to it can execute the changed code. Ignore test code (`#[cfg(test)] mod tests`,
`#[test]`, `tests/`, `benches/`, `examples/`, `e2e/`, mocks). Follow:
- direct calls, method calls, closures, function pointers, macros (`macro_rules!` bodies run at their call sites)
- trait dispatch: a call through `dyn Trait` or `Arc<dyn Trait>` reaches every impl in the workspace; a call through
  a generic bound (`fn f<T: Trait>(x: T)`) reaches the impls for the types its callers pass (when you can't tell,
  every impl). A trait's default method runs for impls that don't override it.
- implicit calls: `From`/`TryFrom` via `?`, `.into()`, `.try_into()`; `Display`/`Debug` via formatting; `Drop`;
  `Deref`; `Default`; custom `Serialize`/`Deserialize` impls and `#[serde(...)]` attributes (they run wherever the type
  is serialized or deserialized); `Encryptable`/`Decryptable`/`KeyStore` style generic helpers reach the impls of
  the types handed to them.
- **types crossing the boundary**: a changed type that is passed to or returned from exports (`#[derive(Tsify)]`,
  `#[bitwarden_ffi::wasm_record]`/`wasm_object`, `uniffi::Record`/`Enum`/`Object`/`Error`, error enums returned in
  `Result`) reaches every export whose parameters or return type contain it, also nested inside another type, and the
  functions that build or read it. Same for a changed error type: every export that can return it.
- generated API clients (`crates/bitwarden-api-*`): a change there reaches the exports that call the changed
  operation. (These crates are regenerated from the server; their diff counts like any other.)
- `Cargo.toml`/`Cargo.lock`/`rust-toolchain.toml`: a dependency or feature change reaches the exports that use the
  changed dependency's API, or `*` of a binding when it changes how all of it is built. Pure CI, docs, scripts, and
  TypeScript/Swift/Kotlin test harness changes reach nothing.

Removed code: trace from the base commit (`<sha>^`). Dead code (nothing outside tests calls it, and it isn't an
export) reaches nothing: say so in a comment. Code only reachable from a binary's `main` (the `bw` CLI, tools) is not
an export: note it in a comment, no line.

## File format (`pr-<n>.txt`, in the staging folder you're given)

- Line 1: `# confidence: high|medium|low — <why>`
- Then `# Changed items: ...` comment lines.
- One export per line as above. `#` comments freely: explain paths briefly (`# Folder::try_from <- FoldersClient::create`).
  Tag exports reached only through a type crossing the boundary, a trait impl, a macro, or a dependency with a
  comment saying which.
- Nothing affected: just the comment lines explaining why. Comment-only, formatting-only or test-only PRs:
  `# confidence: high — no behaviour change` and no items.

## Report

When all your PRs are done, reply with one line per PR: `pr-<n>: <exports> exports, <confidence>, <one-phrase summary>`.
Keep it short; the files are the deliverable.
