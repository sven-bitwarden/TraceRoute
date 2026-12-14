# Blind labelling brief: which API endpoints does a server PR affect?

You are producing ground truth for a benchmark of TraceRoute, a tool that maps a changeset of the bitwarden/server repo
to the ASP.NET Core endpoints (and other entry points) whose e2e tests CI should run. Your labels are the answer key.
CI uses the result to decide which e2e tests to run. **Missing an endpoint is the costly error:** a regression ships
untested. An extra one only wastes test time. Be exhaustive about recall, honest about precision.

## Blind rules (strict)

`<TraceRoute>` is the root of the TraceRoute checkout.

- Do NOT run TraceRoute, and do not read its output (`/tmp/tr-bench*`, `benchmark/results/`), its source
  (`<TraceRoute>/src`), `benchmark/holdout/`, or other labellers' files in the staging folder.
- You MAY read `<TraceRoute>/benchmark/README.md` (conventions), this brief, and existing
  `<TraceRoute>/benchmark/expected/pr-*.txt` files (format examples).
- `~/source/server` is READ-ONLY. Do not check out, switch branches, create worktrees, build, or modify anything there.
  Inspect code at a commit with git, e.g.:
  - `git -C ~/source/server show <sha> --stat` and `git -C ~/source/server show <sha> -- <path>` (the PR's diff; each
    PR is one squash-merge commit `<sha>`, so the code before it is `<sha>^`)
  - `git -C ~/source/server grep -n -w '<Name>' <sha> -- '*.cs' ':!test' ':!bitwarden_license/test'` (find callers
    at that commit)
  - `git -C ~/source/server show <sha>:<path>` (read a file at that commit)

## What to list

For each changed member in non-test code (ignore test projects), trace every static call path backwards to entry
points, as of the PR's commit (`<sha>`; for removed members, as of `<sha>^`). Static over-approximation: a route counts
if *some* request to it can execute the changed code. Follow:
- direct calls, lambdas, local functions, delegates/method groups
- interface dispatch (DI-resolved services: a call to `IFooCommand.RunAsync` reaches `FooCommand.RunAsync`), virtual
  and override dispatch, generic base classes (respect type arguments: `IRepository<Gadget>` calls don't reach
  `WidgetRepository`)
- actions that call other actions (obsolete aliases), base-controller actions exposed by derived controllers
- attributes: a changed attribute class affects the actions/controllers it decorates (and via parameters)
- **constructors** (rule since 2026-12-10): a constructor change that only adds, removes, swaps or renames injected
  dependencies (parameters stored in fields or properties, a primary constructor's parameter list, `?? throw` guards)
  reaches **nothing** by itself: the members that use a new dependency changed too and are traced on their own, and a
  broken DI registration is left to DI validation (`ValidateOnBuild`), not to e2e test selection. Don't list a
  controller's other actions, or a service's other callers, because of such a change. A constructor with logic
  (computing, validating, copying data, calling anything) reaches every route that creates or uses the type, like any
  changed member: a model's constructor wherever the model is built or bound, a service's wherever it's resolved.
- **model binding and serialization**: a changed request model (property, validation, `IValidatableObject.Validate`,
  ctor) reaches every action that binds it (parameter type, also nested inside another bound model). A changed
  response model reaches every action that returns it (directly or nested).
- **feature-flag keys** (rule since 2026-12-10, third): adding, removing or changing a `FeatureFlagKeys` constant (or one
  of another `[FlagKeyCollection]` class) changes the flags `IFeatureService.GetAll` returns, by reflection or a source
  generator, so it reaches `GET /config  [Api]` (`ConfigResponseModel.FeatureStates`), besides whatever reads the constant.
- **framework callbacks**: members called by the framework, not by code (options setup/validators, token providers,
  Identity stores, `IOperationFilter`, `ToString` used in logging, EF `OnModelCreating`/entity configurations) reach
  whatever uses the type that registers/uses them. If that's only its DI registration, see the next rule.
- **DI registrations** (rule since 2026-12-10, second): a changed service registration (`services.AddScoped<IFoo, Foo>()`,
  `TryAddScoped`, `AddSingleton`, `AddTransient`, keyed variants, the `typeof(...)` forms, with or without a factory
  lambda) changes what code gets when it resolves `IFoo`, so it reaches whatever calls `IFoo`'s members (the service
  type's, the first type argument), **not** the host's startup. A registration added for a new service reaches only the
  new code that calls it, which is traced on its own; a removed one, what called the service at `<sha>^`. Likewise a
  framework callback or constructor with logic whose type is only created by its DI registration reaches the callers of
  the service it's registered as. Registration by scanning (`AddScenes` registering every type that implements
  `IScene`) is the same: a scanned type reaches what calls the interface it's found as. List the startup entry (`entry Startup.ConfigureServices  [startup, Host]`) only when
  the change can't be pinned to a service of the solution: `Startup`/`Program` themselves, the middleware pipeline,
  options, authentication or MVC setup, a call to a registration helper that does more than register services, a
  statement that isn't a registration, or a service only the framework resolves (its service type is the framework's:
  `IHostedService`, `IStartupFilter`, `IConfigureOptions<T>`, Identity's and IdentityServer's interfaces).
  A call to a registration helper whose every statement registers a service of the solution, directly or through
  another such helper (`services.AddPolicyServices()`, in any project), counts as those registrations (rule since
  2026-12-14, the user's decision): adding, removing or changing that call, or a statement in such a helper, reaches
  what calls those services, not the startup of the hosts that call the helper.
- **Quartz jobs** (rule since 2026-12-11, the user's decision): no API endpoint runs a Quartz job, so e2e tests can't
  cover one. Don't list `Quartz job` entries, and a job's registration (`services.AddTransient<SomeJob>()`) or schedule
  (the jobs a `JobsHostedService` adds) reaches nothing, in particular not the host's startup. Code a job shares with
  routes is still traced through those routes. Older labels keep their `Quartz job` lines; they aren't scored.
- **Aspire app hosts** (`AppHost`) only orchestrate local development: don't list them.
- **New enum values** (rule since 2026-12-11, the user's decision): a value added to an enum reaches only the code that
  names it (and that code's callers), not every action that binds or serializes the enum. `GET /public/policies/{type}`
  accepting a new `PolicyType` in its route isn't listed for it. Renumbering or removing existing values still reaches
  everything that binds or stores the enum.
- **Deleted routes** (rule since 2026-12-11, the user's decision): a route the PR deletes (no action serves it at `<sha>`)
  has nothing left to test, so don't list it, even when a removed member reaches it at `<sha>^`. A route whose action is
  renamed or moved but still served at `<sha>` is listed.
- **Swagger generation** (rule since 2026-12-11, the user's decision): code that only `AddSwaggerGen`'s configure lambda
  runs (`SwaggerGenOptions` setup: filters it registers, `InitializeSwaggerFilters`, servers, operation ids) runs when the
  host builds its OpenAPI document, so it reaches that host's Swagger document entry, **not** its startup:
  `entry GET /specs/{documentName}/swagger.json  [Swagger document, Api]`, `entry GET /swagger/{documentName}/swagger.json
  [Swagger document, Identity]` (the template is the host's `UseSwagger` `RouteTemplate`, default
  `swagger/{documentName}/swagger.json`). A test can fetch it to check the document still builds.
- **SQL**: a changed stored procedure/function/view/table in `src/Sql` reaches routes through the Dapper repository
  method that names it (string literal `"[dbo].[Name]"`), and on to that method's callers. Mark these `# via SQL`.
  A Migrator script (`util/Migrator/DbScripts*`) or EF migration that only mirrors a `src/Sql` change adds nothing.
  **Added columns** (rule since 2026-12-14, the user's decision): a table or view change that only adds columns reaches
  only the code that uses a new column: procedures that name it or INSERT/MERGE into the object, and the C# that reads
  or writes the new property. A procedure or query that selects every column (`SELECT *`, a view over the table) only
  hands the new column along, so its other readers aren't listed. A new column is new code: what uses it changed too.
- Razor views (`.cshtml`) in Admin: the controller actions that render them.
- **project and lock files** (rule since 2026-12-11, the user's decision): a `.csproj` change that only adds or removes
  `ProjectReference`, `PackageReference` or `FrameworkReference` items or `InternalsVisibleTo`, or edits comments,
  reaches nothing by itself: a reference only loads code when something calls it, and that code is traced on its own
  (a removed one compiled only because nothing used it). A `packages.lock.json` reaches its own executable (that host's
  startup entry) only when a package it already had resolves to another version; packages added or removed reach
  nothing, and a library's lock file reaches nothing (each executable's own lock file lists everything it runs). Any
  other project-file change (a package version, a property, the `Sdk`) reaches every executable that includes the
  project: their startup entries. A `Directory.Build.props` or `.targets` is the project file of every project under
  its folder. A change that only sets which warnings fail the build or how packages are restored and audited
  (`NoWarn`, `WarningsAsErrors`, `WarningsNotAsErrors`, `TreatWarningsAsErrors`, `NuGetAudit*`,
  `RestorePackagesWithLockFile`) builds the same code and reaches nothing; `Nullable` and `GenerateDocumentationFile` do
  change what runs (MVC's implicit `[Required]`, Swagger's descriptions), so they're host-wide.

Stop at entry points; non-HTTP ones are listed as `entry` lines (see below). Use `git grep` liberally; enumerate
callers exhaustively rather than guessing. Dead code (no production callers; tests don't count) reaches nothing:
say so in a comment.

## File format (`pr-<n>.txt`, in the staging folder you're given)

Follow the existing expected files exactly (look at a few first, e.g. pr-8808.txt, pr-8781.txt, pr-9112.txt):
- Line 1: `# confidence: high|medium|low — <why>`
- Then `# Changed members: ...` comment lines.
- `VERB /template  [Host]` for each controller route (two spaces before `[`). Host = the project that declares
  the controller (`Api`, `Identity`, `Admin`, `Billing`, `Sso`, `Scim`, `Events`, `Notifications`, `Icons`, ...).
  Template: controller `[Route]` + action template, combined like ASP.NET does, keep constraints as written
  (`{id:guid}`), lowercase/uppercase as written, leading `/`. `~/` or `/`-prefixed action templates override the
  controller's. `[controller]`/`[action]` tokens expanded (`Async` suffix dropped for `[action]`). No route template
  at all: conventional `/{Controller}/{Action}`. One line per (verb, template); an action with `[HttpPut]` and
  `[HttpPost]` gives two lines. Derived controllers expose their abstract base's actions under their own routes.
- `minimal-api VERB /template  [Host]` for minimal-API routes (`MapGet`/`MapPost`...).
- `entry Class.Member  [kind]` or `entry Class.Member  [kind, Host]` for non-HTTP entry points. Kinds:
  `hosted service` (`StartAsync`/`ExecuteAsync`), `IdentityServer` (the
  framework-called method, e.g. `ValidateAsync`), `SignalR hub`, `startup` (`Startup.ConfigureServices`/`Configure`,
  name the host), `middleware` (`X.Invoke`/`InvokeAsync`; one entry, never all the host's routes), `CLI`,
  `minimal API` (the mapping method), `event handler`/`queue processor` if relevant.
- `#` comments freely: explain each path briefly (`# A -> B -> C`). Tag routes reached only via constructor,
  model binding, serialization, attribute, SQL or framework callback with a comment saying which.
- Nothing affected (e.g. only dead code): just the comment lines explaining why.

When a PR is comment-only, formatting-only, or test-only in effect, still write the file, with
`# confidence: high — no behaviour change` and no items.

## Changing a label later

Labels are only changed on purpose, never to match the tool. Whoever edits a committed label adds a line under its
confidence line, and the commit says the same:
`# changed <date>: <what and why>; prompted by TraceRoute's output: yes|no`
A change prompted by the tool's output makes that PR less independent of the tool; say so rather than hide it.

## Report

When all your PRs are done, reply with one line per PR: `pr-<n>: <routes> routes, <entries> entries, <confidence>, <one-phrase summary>`.
Keep it short; the files are the deliverable.
