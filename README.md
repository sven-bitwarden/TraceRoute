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
```

Until it's installed as a tool, run it with `dotnet run --project projects/TraceRoute/src/TraceRoute -- <args>`.
To install: `dotnet pack projects/TraceRoute/src/TraceRoute -o /tmp/nupkg && dotnet tool install -g TraceRoute --add-source /tmp/nupkg`.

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
      "changes": ["RestoreOrganizationUserCommand.RepositoryRestoreUserAsync"] }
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

- **`endpoints`**: run these endpoints' tests.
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

The solution should be restored (`dotnet restore`) so that types resolve. Test projects, Aspire app hosts, and checked-in generated code (files marked
`<auto-generated>`, such as EF migration snapshots) aren't loaded, which keeps large solutions quick.
