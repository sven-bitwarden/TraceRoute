# TraceRoute

Point it at a change; it tells you which ASP.NET Core routes can reach the C# or SQL you changed.

```sh
# two commits (head defaults to HEAD), run from inside the repo
trace-route 9d80643f60 HEAD

# a unified diff, from a file or stdin
trace-route changes.diff
gh pr diff 1234 | trace-route -

# somewhere else
trace-route --repo ~/source/server --solution ~/source/server/bitwarden-server.slnx main feature-branch

# every controller route the solution serves, as checked out: the whole suite a selection is part of
trace-route --all-routes
```

Until it's installed as a tool, run it with `dotnet run --project src/TraceRoute -- <args>`.
To install: `dotnet pack src/TraceRoute -o /tmp/nupkg && dotnet tool install -g TraceRoute --add-source /tmp/nupkg`.
The package is precompiled (ReadyToRun) for macOS on Apple silicon and Linux x64, with a portable fallback for anything
else. That saves 1.5-3 s a run over `dotnet run`. A trace of the server takes 4-10 s once its project load is cached,
and 10-15 s when MSBuild has to load the projects.

## Build and test

Needs the .NET 10 SDK (see `global.json`); the tests drive git, so they need a git on the path.

```sh
dotnet build TraceRoute.slnx
dotnet test TraceRoute.slnx
```

Commands in this repo's docs run from its root. `benchmark/` scores the tool against hand-labelled bitwarden/server
and sdk-internal PRs (see `benchmark/README.md`); `AGENTS.md` holds the design notes and decisions.

## The SDK: sdk-internal

Pointed at bitwarden/sdk-internal (a repo with a root `Cargo.toml`), the same tool lists the functions the SDK exports
to the clients, through wasm-bindgen (`[wasm]`: web, browser, desktop) or UniFFI (`[uniffi]`: iOS, Android), that can
run the changed Rust, or that call given server routes:

```sh
trace-route --repo ~/source/sdk-internal main HEAD          # a Rust change
trace-route --repo ~/source/server --json - main HEAD | trace-route --repo ~/source/sdk-internal --routes -
trace-route --repo ~/source/server --sdk ~/source/sdk-internal main HEAD   # both at once: routes, then SDK exports
```

```
CiphersClient.decrypt_list  [wasm]
    --> CiphersClient::decrypt_list
FoldersClient.create  [uniffi]
    --> POST /folders  [Api]
```

It needs rust-analyzer (`rustup component add rust-analyzer`), which indexes each commit once (1-3 minutes, cached);
after that a trace takes about a second. `*  [wasm]` means every export of that binding. With `--sdk`, the JSON gains
an `sdk` section with the same shape as the SDK's own JSON: `exports`, `hosts`, `entryPoints`, `untraced`, `ignored`. Each
export and entry point lists the rules that found it in `needs` and `uses`, as endpoints do, and `--without` switches
the SDK's rules off too (`ChangedItem`, `Reference`, `SelfType`...; see AGENTS.md).

## Output

```
PUT /organizations/{orgId}/users/{id}/restore  [Api]
  OrganizationUsersController.RestoreAsync
    --> RestoreOrganizationUserCommand.RepositoryRestoreUserAsync

PATCH /v2/{organizationId}/users/{id}  [Scim]
  UsersController.Patch
    --> RestoreOrganizationUserCommand.RepositoryRestoreUserAsync

Other entry points
  EmergencyAccessNotificationJob.ExecuteJobAsync  [Quartz job, Api]
    --> EmergencyAccessService.SendNotificationsAsync

Unknown
  SomeService.UnusedAsync
```

Each route shows its host project, the controller action, and the changed members that reach it (`-->`).
**Other entry points** lists non-HTTP entry points that reach a change:
- Quartz jobs
- hosted services
- IdentityServer implementations
- SignalR hubs
- startup code
- middleware
- minimal-API mappers: the method that calls `MapGet`/`MapPost`/`MapGroup`..., because their route templates aren't
  built yet

A DI registration (`services.AddScoped<IFooCommand, FooCommand>()`) reaches whatever calls `IFooCommand`, not the
startup of every host that runs it; a change to registration code that can't be pinned to a service of the solution
(options, middleware, a call to another registration helper, a service the framework resolves) is still host-wide.

Besides calls, it follows code that runs without being called by name: a changed constructor reaches whatever uses
the object, a request or response model's property reaches the actions that bind or return the model, a framework
callback (`IValidatableObject.Validate`, an options validator) reaches wherever its type is used, and a changed stored
procedure, view or table reaches the C# that names it.

Changes that reach none of these are listed under **Unknown** as `Class.Method`. `-v` adds the change kind and the
call chain, says why each Unknown is Unknown (`nothing calls it: X, Y`, `named in a Razor view: X`, ...), and lists
routed changes whose walk also ended somewhere else, under **Dead ends**:

```
    --> RestoreOrganizationUserCommand.RepositoryRestoreUserAsync (modified)
          via UsersController.Patch -> PatchUserCommand.PatchUserAsync -> ... -> RestoreOrganizationUserCommand.RepositoryRestoreUserAsync
```

`benchmark/` measures the tool against hand-checked server PRs; see its README.

## JSON, for CI

`--json <file>` also writes the result as JSON; `--json -` writes it to stdout instead of the text. It's meant for
picking which endpoints' e2e tests to run, so it never drops what it can't account for:

```json
{
  "version": 1,
  "endpoints": [
    { "host": "Api", "verb": "PUT", "template": "/organizations/{orgId}/users/{id}/restore",
      "actions": ["OrganizationUsersController.RestoreAsync"],
      "changes": ["RestoreOrganizationUserCommand.RepositoryRestoreUserAsync"],
      "needs": ["ChangedMember", "Call"], "uses": ["ChangedMember", "Call", "Dispatch"] }
  ],
  "hosts": [
    { "host": "Admin", "kind": "startup", "name": "Startup.ConfigureServices", "changes": ["..."] }
  ],
  "entryPoints": [
    { "host": "Api", "kind": "Quartz job", "name": "EmergencyAccessNotificationJob.ExecuteJobAsync", "changes": ["..."] }
  ],
  "untraced": [
    { "reason": "not C# or SQL, and in no project", "file": "Directory.Build.props" },
    { "reason": "named in a Razor view", "file": "...", "member": "...", "stopsAt": ["AdminHelper.Format"] }
  ],
  "ignored": [
    { "reason": "nothing calls it", "file": "src/Core/SomeService.cs", "member": "SomeService.UnusedAsync" },
    { "reason": "documentation", "file": "README.md" }
  ]
}
```

- **`endpoints`**: run these endpoints' tests. `needs` lists the rules of the trace every path to it takes (without
  one, it isn't found) and `uses` those any path takes, so a wrong route can be blamed on a rule and `--without` can
  measure it. Entry points carry them too.
- **`hosts`**: changes that affect every request to a host (startup code, and files that aren't code in a project
  the host includes: project and lock files, settings, views), so the host's whole suite applies.
- **`entryPoints`**: other entry points that reach a change: jobs, hosted services, IdentityServer, SignalR hubs, and
  minimal-API mappers (whose routes aren't built yet).
- **`untraced`**: changes the tool couldn't follow to an end, each with a reason and, in `stopsAt`, the members where
  it ran out: files outside every project that are neither C# nor SQL, mail templates nothing names, files it
  couldn't reconstruct, projects that failed to load, types nothing names that reflection could create, SQL scripts
  that define no object, walks cut off by `--max-depth`.
  If it isn't empty, the selection may be incomplete, and the caller decides how far to widen it.
- **`ignored`**: where traces ended in code that can't run in production, with why: methods nothing calls (dead or
  test-only code), static fields nothing reads, types nothing names and reflection can't find, EF migrations, SQL
  objects no C# names, documentation, repository tooling, test files. Not gaps; listed so a reviewer can check the call.
- **`filteredOut`**, only with `--show-filtered-out`: the endpoints and entry points the narrowings removed (the rules
  that drop a call when the object it's made on can't be the changed type), each with `filteredOutBy`. Not part of the
  selection; for judging the narrowings.

A run that fails exits non-zero and its JSON shouldn't be trusted. Exit 0 with `endpoints`, `hosts`, `entryPoints`
and `untraced` all empty is a claim that no endpoint can be affected.

Progress, timings and notes (skipped files, ignored test changes) go to stderr, so stdout stays clean for piping.

## Options

| Option | |
|---|---|
| `--repo <dir>` | git repository the change belongs to (default: current directory) |
| `--solution <path>` | `.sln`/`.slnx` to load (default: the one at the repo root) |
| `--include-tests` | also search test projects for callers and trace changes in them |
| `--max-depth <n>` | how many calls deep to walk (default 64) |
| `-v`, `--verbose` | show change kinds and call chains |
| `--json <file>` | also write the JSON result to `<file>`; `-` writes it to stdout instead of the text |
| `--sdk <dir>` | also list the SDK exports (an sdk-internal checkout) that call the routes found |
| `--routes <file>` | in an SDK repo: trace these server routes instead of a change (TraceRoute's JSON, or `VERB /template  [Host]` lines; `-` for stdin) |
| `--no-cache` | load the solution with MSBuild even when a cached load matches |
| `--without <rules>` | switch rules of the trace off (comma-separated ids, as in `needs`), to measure what they add |
| `--show-filtered-out` | also list, under `filteredOut`, what the narrowings removed and which removed it |

**Caches** live in `~/.cache/trace-route` (`$TRACE_ROUTE_CACHE`): what MSBuild said about each project, keyed by the
repo's project files; C# files added or deleted since are applied (a hit skips MSBuild's 7-8 s), and rust-analyzer's index of each SDK
commit traced (a miss takes 1-3 minutes). Delete the folder to start over.

The solution should be restored (`dotnet restore`) so that types resolve. Test projects, Aspire app hosts, and checked-in generated code (files marked
`<auto-generated>`, such as EF migration snapshots) aren't loaded, which keeps large solutions quick.
