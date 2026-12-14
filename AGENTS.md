# TraceRoute: agent notes

Keep this file current: it's the memory the next agent starts from.

## Working in this repo

Repo: github.com/sven-bitwarden/TraceRoute. Paths in these docs are relative to the repo root.

| What | Command |
|---|---|
| Build | `dotnet build TraceRoute.slnx` |
| Test | `dotnet test TraceRoute.slnx` |
| Run | `dotnet run --project src/TraceRoute -- <args>` |
| Benchmark | `benchmark/run.sh` (see `benchmark/README.md`) |

Rules:
- **Every behaviour change comes with tests.** Done means `dotnet build` and `dotnet test` pass with zero warnings
  (warnings are errors).
- **Package versions go in `Directory.Packages.props`.** Never put `Version=` on a `PackageReference`.
- **Keep this file current**: decisions, limitations, gotchas.
- **Don't commit or push unless asked.**
- C# style: primary constructors for classes that take dependencies; the `field` keyword for lazily cached properties
  (`=> field ??= ...`); names that describe the role, not the mechanics; simplicity and fewer lines over abstractions,
  options or validation that don't earn their keep; file-scoped namespaces, one public type per file unless the types
  are tiny records that belong together.

## Purpose

Given a change (a unified diff, or two commits), list the ASP.NET Core controller routes whose call graphs reach the
changed C# members, plus other recognised entry points (jobs, hosted services, minimal-API mappers...). It
deliberately **over-approximates**: a reported route *can* reach the change, not *does*. `benchmark/` scores it
against hand-checked server PRs: run it before and after any change to `Analysis/`, and add a row to its results with
its per-PR scores in `benchmark/results/`. Fixes come only from the tuning set's failures, never from
`benchmark/holdout/` (its totals are the honest number); labels are never edited to match the tool. See
`benchmark/README.md` ("Suites, results and label changes").

**What it's for:** CI runs it on a changeset to pick which API endpoints' e2e tests to run. So a missed route (an
untested regression) costs far more than an extra one (test time), and anything the tool can't account for must be
visible to the caller as "widen the selection", never dropped silently. The human-readable text is for debugging a
selection; the caller's contract is the machine output.

## Target design (agreed 2026-12-09)

Changed lines map to endpoints, and endpoints map to e2e tests. The two maps come from different places and change
for different reasons, so only the first lives here:

```
diff ──► [impact] ──► impact JSON ───┐
solution ──► [endpoints] ──► catalog ├──► [select, in CI] ──► tests to run, or "widen", and why
e2e run ──► recorder ──► test map ───┘
```

- **`impact`** (today's command, `--json`): `endpoints` (a deleted one marked `deleted`), `hosts` (host-wide scopes), `entryPoints`, `untraced`.
  "Nothing to run" must be a positive claim: a failure exits non-zero, and every gap lands in `untraced`.
- **`endpoints`** (first cut: `--all-routes`, controller routes as `VERB /template  [Host]` with constraints kept;
  `benchmark/routes.txt` is its output, the denominator of the benchmark's "suite run" share): every endpoint in the solution, no diff. It defines the endpoint id the test map keys
  on: host + verb + template with route constraints stripped (`{id:guid}` → `{id}`), the form ASP.NET's
  `RoutePattern.RawText` gives at runtime, so a recorder can emit the same key. Joined with the test map, it shows
  endpoints with no tests and stale map entries.
- **Test map and selection** live in the server and CI repos: a middleware logs the test name (from a request
  header) with the matched route pattern during a full e2e run; CI joins the impact with that map and applies its
  own policy to `hosts` and `untraced`.

Source layout follows the stages: `Changes/` (diff → changed files), `Analysis/` (load, member diff, reference
search, caller walk, impact), `Endpoints/` (what counts as a route or an entry point; the catalog goes here),
`Output/` (JSON contract, text for debugging). There is no `Impact/` folder: a namespace named like its `Impact` type
breaks every reference to the type.

Order of work:
1. **Done:** JSON with the four sections; nothing is dropped silently (see Decisions). `score.py` scores the JSON
   and reports how many PRs would widen.
2. **Done:** dead ends are classified. Dead code, EF migrations, documentation and repository tooling go to an
   `ignored` list with reasons; everything else stays `untraced`.
3. The `endpoints` catalog command with the stable id, which `endpoints` in the impact JSON then carries.
4. **Done:** recall bridges (implicit callers, see Pipeline): constructors, framework callbacks, model binding and
   serialization, SQL objects to the Dapper code that names them, middleware and `MapGroup` mappers. Open: Razor
   views to their actions, `.csproj`/`appsettings` changes to their hosts, the hosts of library-declared entries.
5. **Done:** `this`-dispatch narrowing. Open: the text tree.

## Pipeline

1. **`Changes/ChangeSet`**: works out both sides of every changed `.cs` file.
   - Commits: `git diff --name-status -M` plus `git show <rev>:<path>`.
   - Diff (`Changes/UnifiedDiff`): reads the blobs named on git's `index` lines when the repo has them. Otherwise
     it replays the patch against the working tree, in reverse if the tree is the new side, forward if it's the old.
2. **Load** (`Analysis/SolutionLoader`): test projects aren't loaded at all. Their paths come from the `.sln`/`.slnx`
   (via `Microsoft.VisualStudio.SolutionPersistence`), and the rest go into a temp `.slnx` with absolute paths, which
   is what gets opened. Then checked-in `<auto-generated>` documents are dropped (see Decisions).
3. **Overlays**: the solution is loaded once from the working tree, then `SolutionLoader.Apply` rewrites documents to
   produce a *base* solution and a *head* solution. Commit mode overlays every tracked `.cs` file that differs from
   the commit. Diff mode can only overlay the diff's own files.
4. **`Analysis/MemberDiff`**: a syntax-level diff. Members are keyed by containing type + signature and compared with
   `IsEquivalentTo`, so whitespace and comments don't count. A type's own declaration (attributes, base list, primary
   ctor) is its own "member", so a controller `[Route]` change impacts every action. When the only change is
   interfaces added to the base list, the change is those interfaces' members (calls through them); properties and
   events stand for their accessors, which code never names (#8437 widened on `get_PolicyType`).
5. **`Analysis/References`** finds where code uses a symbol (call sites, type names, string literals naming SQL
   objects); **`Analysis/CallerGraph`** walks those uses up to routes and entry points, a reverse BFS over its **own
   reference search** (see Decisions):
   - Candidate documents come from an identifier index built once per solution, and only the names in them get bound.
   - A call site counts when the member it binds to is the changed member, or one of its *contracts*: an implemented
     interface member or an overridden base member, with type arguments that unify. That's how DI-resolved
     `IFooCommand` calls get followed, while `IRepository<Gadget>` calls don't reach `WidgetRepository`.
   - Reference sites map to their enclosing member, so lambdas and local functions belong to their method.
   - Results are cached per symbol.
   - A controller action is recorded as a route, but the walk keeps going from it: other actions can call it
     (`[Obsolete]` POST aliases of PUT/DELETE actions, wrappers through private helpers). An action nothing calls is
     not a dead end. Names inside `nameof(...)` aren't calls: continuing past actions first turned
     `RedirectToAction(nameof(Index))` and `Url.Action(nameof(ExternalCallback))` into false routes.
   - `Endpoints/EntryPoint`s: `Startup`/`Program` methods, methods that call `MapGet`/`MapPost`/.../`MapGroup`
     (minimal-API mappers, whose handler lambdas fold into them), middleware (`Invoke`/`InvokeAsync` taking an
     `HttpContext`), and the framework-called members (public, or implementing/overriding something) of Quartz jobs
     (`IJob`), hosted services, IdentityServer implementations and SignalR hubs. Helpers on those types are traced on.
     A hosted service's are only what it implements or overrides (2026-12-11): the public
     `AzureQueueHostedService.ProcessQueueMessageAsync` was an entry, which hid `StartAsync`, the label's, behind it (#8640).
   - A member of an attribute class (anything deriving from `System.Attribute`), or the class itself, is also
     "called" wherever the attribute is applied, because ASP.NET reads it (binding metadata, filters) without a call
     in code. On a parameter or method that's the method; on a controller, every action it and its subclasses
     declare. Usages are the attribute's constructor references inside `[...]`, including derived attributes', so
     `[BindOrganization]` counts for `BindOrganizationAttribute` (#8933). A change to an attribute's own declaration
     starts from those decorated members. Code that creates one with `new` counts too (2026-12-14): it hands the instance
     to the framework, as Api's `PublicApiControllersModelConvention` does with `controller.Filters.Add(new
     ExceptionHandlerFilterAttribute(...))`. Until then a change to that global exception filter's `OnException` was
     `ignored` as dead code, and CI would have run nothing for it (#8684, harmless there: the same IL).
   - **Implicit callers**, for code that runs without a call by name (`Tracing/Steps`: `ConstructorStep`, `StaticConstructorStep`, `FrameworkIlStep`, `FrameworkCallbackStep`, `ReflectionStep`, `SerializerStep`, `ControllerStep`, `FrameworkArgumentStep`):
     - A constructor's callers are also its type's instance members: a constructor with logic runs for every use of
       the object. A controller's constructor reaches its actions. A static constructor's are all the type's members
       (#8137's `AssemblyHelpers`). A type with no instance members of its own has the type as its constructor's caller:
       it's used wherever it comes from (2026-12-12). Dapper's `InstallationRepository` declares only constructors, so
       reading `GlobalSettings` in one was a dead end (#7228, #7569, #7898, #8438, #9142 widened); now it reaches its DI
       registration, so what calls `IInstallationRepository`. Its bases' members instead: a response model's constructor
       reached every reader of the shared `ResponseModel.Object` (60 tuning PRs ran whole suites), and a
       `ListResponseModel<T>` subclass stopped at the base's `Data` setter.
     - Except a change that only adds, removes or renames stored dependencies (`ConstructorDependenciesSeed`):
       an explicit constructor that only assigns its parameters (`?? throw` allowed) or passes them to `base`/`this`,
       a class's primary-constructor parameter list, or a private field holding one. It's `ignored`: the members that
       use a new dependency changed too, and a broken registration is DI validation's job (`ValidateOnBuild`, plus
       `AddControllersAsServices` for controllers), not e2e selection's (decided 2026-12-10). A parameter on both sides
       must keep its type and storage. An added parameterless constructor, or one with an attribute (`[JsonConstructor]`), isn't one:
       serializers and `new()` constraints call it (#7845, #9115: 2 silent misses). A declaration whose names only bind elsewhere (a `using` swap) is still traced,
       since its text can't show what moved. Records are left out: their parameters are data.
     - A member the framework calls (implements or overrides a member declared outside the solution, carries a
       runtime attribute other than `[NonAction]`, or follows a convention) has its *type* as a caller. A
       `[NonAction]` helper counted, and walked to its controller type, which had no callers, so #8647 widened. The conventions are Newtonsoft's
       `ShouldSerializeX` and minimal-API binding's static `TryParse`/`BindAsync`, only when they bind their own type
       (an `out` parameter or return of it): `AccessAuditEventKindNames.TryParse(name, out AccessAuditEventKind)` is
       a helper, and treating it as binding made its static class a dead end (#8507, #8685, #8956).
     - Except a method that overrides or implements one of ASP.NET Core Identity's (`FrameworkIlStep`, 2026-12-11):
       Identity's IL says where it's called. `Analysis/FrameworkIl` reads the *implementation* assemblies
       (System.Reflection.Metadata; a reference-pack path `packs/X.Ref/<v>/ref/<tfm>/F.dll` maps to
       `shared/X/<v>/F.dll`; .NET's own libraries are left out) and walks up from the framework member through its
       callers (`call`, `callvirt`, `newobj`, `ldftn`) and what each caller overrides or implements. Members key by type
       metadata name and method name (overloads merged: more callers, never fewer); async state machines, lambdas and
       local functions count as their method. The member's callers are the solution's calls to every public method on
       the way, including the solution interface members a solution type implements by inheriting one
       (`IUserService.GenerateTwoFactorTokenAsync`, which `UserService : UserManager<User>` inherits). It decides
       nothing, so `FrameworkCallbackStep` keeps the type as the caller (registration → startup), when the walk
       leaves what's indexed (a supertype outside the index that declares the name: `IDisposable.Dispose`), passes 2,000
       methods, or ends at a method nothing calls that something else might run: internal, a constructor (DI), or a
       convention name (`Invoke`, `InvokeAsync`, `Configure`, `ConfigureServices`). A public method that nothing calls is
       treated as not running. Only for Identity's assemblies (`Microsoft.Extensions.Identity.*`,
       `Microsoft.AspNetCore.Identity*`) and ordinary methods without runtime attributes. Each assembly is indexed only
       once a walk reaches an assembly it references (its reference table is read first), and closures are cached per
       member. Benchmark: Api's whole suite went on 10 fewer tuning PRs; #8510's expected routes went from 12 of 32 to
       all 32, since Identity's 2FA routes were only found through the host-wide entry before. Expected routes didn't
       drop on any PR. False routes went up by 320, the real callers of the Identity methods that run it (for
       example `UserService.GenerateTwoFactorTokenAsync`). A path through Razor appears too (#8525: Admin's
       `LoginController.Index`, which Razor reaches only through a link). Cost: up to 2 s inside the step per PR.
       Authorization handlers aren't worth the same treatment: `DefaultAuthorizationService` runs every handler from
       `AuthorizationMiddleware.Invoke`, and which one acts depends on the requirement type at run time, which IL can't
       show (2026-12-11: 8 of 86 host-wide tuning PRs have a handler path, 1 only that).
     - So does an instance property, field or event that no code uses: reflection reads it (model binding,
       serialization, configuration binding, Handlebars).
     - A public property that code *does* use is also read where its type is serialized (`Serializers`, 2026-12-10):
       a `JsonSerializer.Serialize*` or `JsonConvert.SerializeObject` call whose value's static type can be the
       property's type (a base or subtype), holds one (type arguments, public properties of solution models), or is
       a `T` constrained to one. Serializing `this` keeps the walk's narrowing, so `Tokenable.ToToken` reaches the
       routes that protect a token, not every caller (#7743: `get-authenticator` reads the removed `Valid` override
       only by serializing it). An `object` or unconstrained `T` that's a parameter makes its method a serializer of
       what its callers pass, up to three methods out (`CoreHelpers.ClassToJsonData` <- `Policy.SetDataModel<T>`);
       from anywhere else it matches nothing, or every property change would reach every helper call.
       `[JsonIgnore]` properties are skipped, unless the attribute has a condition other than `Always` (`WhenWritingNull` still writes and reads them; #7927's 2 silent misses, 2026-12-11). Properties nothing calls keep the broader rule above. A deserializing call
       (`Deserialize<T>`, `DeserializeObject<T>`) writes them the same way, matched by the type it returns (2026-12-11, #8538:
       2 silent misses, new properties of a Send's item data that `ItemIdOf` deserializes).
     - A controller type's callers are the actions an instance can run (`Controllers.ActionsOnAsync`: its own, its
       subclasses', and inherited ones): MVC creates one per request. That's where an `OnActionExecuting` override
       or a property nothing reads ends up.
     - A type's callers are the places its instances come from (`References.IsOrigin`): creations (also a
       target-typed `new()` in a file that names the type), `typeof`, attributes, base lists (the derived type),
       registration and deserialization generics (`AddX<T>`, `Get<T>`, `Deserialize<T>`), lambda parameters, an
       endpoint's signature (actions, public methods of `*Handler`/`*Endpoints` types) and a *public* property or
       field, or a positional record parameter, that holds one (a nested model; serializers and binders don't see
       private fields, which hold injected services). An EF context's `DbSet<T>` is the exception: an entity comes
       from the queries that read the set (`ModelHolderSite`), not from every use of the context, which every
       repository's constructor takes (#8969: a new entity property reached 540 routes that way; 2026-12-11). A type argument in a base list (`IUserRepository :
       IRepository<User, Guid>`) reaches the base's members that take one (`CreateAsync(User)`), not every use of
       the derived type (`References.HandedTo`). A non-endpoint method's parameter, local or return type only passes an instance
       along, so it doesn't count: #8108's new `User.UserKeyId` reached 682 routes through every method taking a
       `User`. An attribute on a controller makes its actions callers. A *static* field or property holding one
       is its own origin, read where it's read (`BulkCollectionOperations.Create`), not its holder type's.
     - Except a DI registration of a service of the solution's (`Registrations.Registering`): a type named in
       `services.AddScoped<IFoo, Foo>()` (or `TryAdd*`, singleton, transient, keyed, `typeof`, created by its factory
       lambda) comes from DI as `IFoo`, so its callers are what code calls on `IFoo` (`Symbols.CalledOn`), not the
       registering method, which led to `Startup.ConfigureServices` and so to every route of every host that runs it.
       A service the framework resolves (its type is or extends a framework type with members, e.g. `IHostedService`,
       `IUserStore<T>`) keeps the registration as its origin: the framework calls it where no code shows. So does an
       implementation that extends a framework type: `UserService : UserManager<User>`'s overrides are called by
       Identity through its own registration, not through `IUserService`; mapping them to `IUserService`'s callers
       turned #8915's 59 Api routes into 342.
       That check is for the registered type itself: a type argument of a type named in the registration
       (`IRotationValidator<IEnumerable<CipherWithIdRequestModel>, ...>`, `GetRequiredService<ILogger<X<T>>>()` in a
       factory) also reaches the service, even when it's an `IValidatableObject` (#8328, #7881). So does code in a
       registration's factory lambda (`Registrations.CreatingInFactory`), which runs when DI creates the service:
       `SalesAssistedRegistrationTokenable.ClearTextPrefix` read in `AddSingleton<IDataProtectorTokenFactory<...>>(sp => ...)`
       reaches what calls the token factory, not startup (#9022: 7 hosts' suites to 0; 2026-12-11). The rule doesn't
       know which container a registration fills, so a private one (the Seeder's `services.AddSingleton(_ =>
       deps.LicensingService())`) reaches every caller of the service (#8451: 14 false routes), and reading
       `GlobalSettings` in its factory reaches every reader of it (#7898: 510, in hosts selected whole anyway).
       An authorization handler's registration (`AddScoped<IAuthorizationHandler, X>()`, `AuthorizationHandlerSite`,
       2026-12-11) reaches where its requirement type comes from when `X : AuthorizationHandler<TRequirement[, R]>` with
       a requirement of the solution's: ASP.NET runs every handler on every check, but this one only acts on
       requirements of its type (`context.Requirements.OfType<TRequirement>()`), so it runs where one is built or read
       (`SecurityTaskOperations.Create` passed to `AuthorizeAsync`, an `[Authorize<TRequirement>]`), not on every request
       of its host (#8802). A policy built in startup (`AddPolicy(..., new TRequirement())`) still leads there. A handler
       implementing `IAuthorizationHandler` itself, or keyed on a framework requirement (`OperationAuthorizationRequirement`),
       keeps its registration. Only authorization: other framework generic bases aren't dispatched on their type argument
       (`UserStore : IUserStore<User>` is called by `UserManager`, not where a `User` comes from).
       Code in Swashbuckle's `AddSwaggerGen` configure lambda (`SwaggerGenSite`, 2026-12-11; a lambda taking a
       `SwaggerGenOptions`), and so the filters and operation-id code it names, runs when the host builds its OpenAPI
       document, not on requests: its caller is the lambda, an entry point of kind `Swagger document` named after the
       document's route (`UseSwagger`'s `RouteTemplate` in the host project, Swashbuckle's
       `swagger/{documentName}/swagger.json` otherwise), e.g. `entry GET /specs/{documentName}/swagger.json  [Swagger
       document, Api]`. CI fetches the document to check it still builds, instead of the host's whole suite (#8972,
       #8204, #7874: Api's and Identity's startup before). The lambda is a walk node of its own (`Symbols.Display`
       shows it as `<enclosing member> (lambda)`); its identity key is its assembly and "lambda expression", fine while
       a host has one such lambda.
     - Likewise a type found by scanning (`ScanningStep`) for an interface of the solution's with members
       (`IScene`) reaches what calls the interface, not the scanning code in startup. A marker interface, a base
       class or a framework type still leads to the scanning code. (The relabellers read the DI-registration rule this
       way for SeederApi's scenes before the tool did; the rule now says so.)
   - **Changed registrations** (`ServiceRegistrationSeed`, rule of 2026-12-10, second): when every statement
     a changed method adds or removes is a DI registration of a solution service, the trace starts from those services'
     members, whatever method holds them (a `ServiceCollectionExtensions` helper, `Startup.ConfigureServices`). A new
     service's registration then reaches only the new code that calls it. A removed registration whose type is gone
     adds nothing (its callers changed too). A call to one of the solution's registration helpers counts as the
     registrations it makes, when every statement of the helper is one (recursively, in any project, the user's decision
     of 2026-12-14: another project's helper is read in its own compilation, `ISourceAssemblySymbol.Compilation`; binding it
     in the caller's crashed 14 benchmark PRs, so until then only the same project's were followed and #8812's five hosts
     calling a library's helper ran whole; a project that gets the library as metadata, not source, still can't read it: Admin's compilation binds
     `Subscriptions.Organization` as a `NonSourceAssemblySymbol`, so #8812's call there stays host-wide, the safe side), and a helper added or removed
     whole starts from its services; a removed call whose helper is gone adds nothing, since the helper's removal is
     traced itself (#7534 renamed a helper, #7676 removed one; 2026-12-11). Any other statement (options, a named
     `HttpClient`, middleware, a framework service) traces the method as before: host-wide, since what it changes
     can't be pinned.
     Registrations also count as a `ServiceDescriptor.Scoped<IFoo, Foo>()` (singleton, transient, keyed) handed to
     `TryAddEnumerable`, `TryAdd` or `Add` (a collection of them too), and an `if` that registers in each branch (2026-12-11).
     #7959 swapped an `if`/`else` of registrations and ran six hosts' suites before.
     A changed authorization handler registration (`IAuthorizationHandler`) stays host-wide, as `LABELLING.md`'s rule for
     a service the framework resolves says: #7389 and #8472 label `Startup.ConfigureServices`. A cut that started it from
     the handler's requirement type, as `AuthorizationHandlerSite` does for the handler's code, lost those two entries and
     was reverted (2026-12-11). #7985's and #8343's labels, which left startup out, were changed to the rule.
     On the tuning set this was the largest single cause of host-wide selections (174 of 449 host-wide entries;
     #9025's two `TryAddScoped` lines selected six hosts' whole suites for one new action).
     - A type with none of those origins and no implicit callers (no framework generic base) comes from wherever
       code names it (`MentionsStep`, `AnyMentionSite`): something the rules don't know creates it there.
       Swashbuckle's `SchemaFilter<T>()`, `ReadFromJsonAsync<T>()`, `ServiceDescriptor.Singleton<I, T>()`, a delegate
       type returned or taken by a method (#8204, #8480, #8605, #8852, #8972, #8106). It must come last: tried before
       the implicit callers, any mention of an authorization handler (a parameter type) counted as "named in code" and
       switched off its framework-argument callers, which lost 11 of #8802's routes and 40 of #8647's.
     - A method, or a static field or property, that only a Razor view names (no code calls it) runs wherever the
       view's host renders views: its callers are the `Main` of every executable that includes the view's project
       (`RazorViewStep`), so the host's whole suite applies. Which action renders a view isn't traced.
       Not an action: a view names one to link to it (`asp-action`), and the request that follows runs it, which is
       its route (2026-12-11; 90 of 99 Razor host-wide entries on the tuning set were links).
   - **Receivers** (`Tracing/WalkNode`, `ThisNarrowing`, `ReceiverNarrowing`): each step remembers the type the code runs as. Walking up from an override
     `S.M` through a call on `this` in a base type keeps `S`, and then only calls on receivers that can be an `S`
     count. That removed #9022's 29 false routes. When the walk has no type yet (a changed member, or one reached as a
     constructor's caller), `S` is the walked member's own type when it derives from the caller's (2026-12-11): taking the
     caller's type (`ExpiringTokenable`) made one token's `TokenIsValid` reach every token factory's `Protect` once
     `TypeParameterNarrowing` constructed it for that type's subtypes (#9022, #8780, #8666, #7500: 30-40 false routes each,
     now 2-7). Unknown receivers (initializers, patterns) never narrow. "Can be"
     is closed-world for a type declared in the solution (`ClosedWorldNarrowing`): its subclasses and
     implementations are all in the solution, so a receiver counts only when one of them is a receiver's subtype.
     (#8349: `ApplicationCacheHostedService.Dispose` reached 108 routes through `IAmazonSimpleEmailService.Dispose`.)
     Runtime proxies (Castle, `DispatchProxy`) would break that; the server only uses them in tests.
     A call on a generic class's own type parameter (`obj.SetNewId()` in `Repository<T, TId>.CreateAsync`) is the caller as
     constructed for the types the walked code runs as (`TypeParameterNarrowing`): its `As`, else an instance member's own
     type, with their subtypes (EF's `Repository<T, TEntity, TId>` passes a model deriving from the entity as `TEntity`).
     Until 2026-12-11 it needed a known `As`, which a member reached as another's caller lacks: a new entity's `Id`, set
     by its `SetNewId`, reached every repository's `CreateAsync` and so whole hosts (#8001: 399 false routes; #8584,
     #8427, #8640). An abstract generic runs only as its subclasses, so its constructions are the bases they declare
     (`CallerGraph.SubclassedAsync`: `Repository<Lease, EfLease, Guid>`) whose argument is such a type: EF's
     `entity.Id` on `TEntity` substituted only `TEntity`, and the open `T` left unified with every repository's
     `UpsertAsync` (#8001: 105 false routes, then 0; suite 94% to 13%). Gotcha: the receiver's type parameter isn't
     a definition (a nullable-annotated copy), so its `SymbolIdentity` key differs from the class's own parameter;
     match parameters by `Ordinal`.
     Likewise a `{Table}` template in an abstract generic repository names only its subclasses' tables
     (`References.ForTableAsync`): `TwoFactorRememberToken`'s repository doesn't derive from `Repository<T, TId>`, and
     its procedures reached every repository through it (#8427: suite 95% to 58%).
     A call on one of the caller's own parameters (`query.Run()` in `GetCountFromQuery<T>(IQuery<T> query)`) is
     decided by what its callers pass (`WalkNode.Passed`, `ParameterNarrowing`): only call sites whose argument
     can be the walked type count, and one that passes on its own parameter carries that up a level. Unknown
     arguments (omitted, `null`) and callers that don't call by name keep counting. Before it (2026-12-10), a
     changed EF query's `Run` reached all 8 callers of `GetCountFromQuery`, each passing another query, and through
     `UserService.DeleteAsync` (a `UserManager` override) six hosts' startups (#8422). Only parameters narrow:
     a local copied from one, a field, or a lambda's parameter doesn't.
   - Actions and entry points are recorded and the walk continues past both. An entry that every path reaches through
     another entry isn't reported again (`BaseJob.Execute` behind a job's `ExecuteJobAsync`); one that some path
     reaches on its own is (`CallerGraph.EntryPointsOf`, 2026-12-10). Until then only the first path found was asked,
     so an entry point that gained callers could hide another: with `RunByType`, a hosted service's
     `AddHostedService<T>` reached Identity's `Startup.ConfigureServices` a step sooner than its own path through
     `AddCustomIdentityServices`, and Identity's startup vanished from #8232 and seven other PRs. Without it, path order still hid 4 entries on the tuning set (#8647, #8703, #8915, #8969), none labelled.
   - Dead ends are classified (`CallerGraph.DeadEndOf`): an ordinary method nothing calls is dead code
     (`ignored`) unless a Razor view names it (and no executable includes the view); a static field or property
     nothing reads is `ignored`; an EF migration type is `ignored`; so is an attribute's constructor when nothing
     applies the attribute. A type nothing names is `ignored` when reflection has nothing to find it by
     (`Discoverable`): no runtime attribute, and no base or interface outside the solution with members to call (not
     `System`'s own, like `IEquatable<T>`, nor a marker like `IAuthorizationRequirement`). Unused requests, responses
     and requirements are dead code (#8108, #8124, #8507, #8630, #8647). So is an exception (a `System.Exception`
     subclass) nothing creates, whatever its bases: only `new` makes one, never DI or a serializer (#8087, #8090;
     2026-12-12). Otherwise it, and a constructor or event with
     no callers, is `untraced`.
   - **AutoMapper profiles** (`AutoMapperStep`, `Analysis/AutoMapperMaps`, 2026-12-11): a `Profile`'s constructor runs
     where code maps a type of its `CreateMap<TSource, TDestination>` calls (`IMapper.Map`, `ProjectTo`; type arguments,
     generic arguments and the source argument's type), not where `AddAutoMapper` scans for it. A map on a generic class's
     own type parameter (`Repository<T, TEntity, TId>.CreateAsync`'s `Map<TEntity>`) is the member as the subclasses that
     pass a mapped type see it. A profile whose types nothing maps is `ignored`. Before, every profile constructor was an
     `untraced` dead end: 6 of 400 tuning PRs widened on new or moved EF entities (#8002, #8411, #8427, #8584, #8637, #7644),
     and a new EF navigation property, which only its profile names, stopped there too.
   - **Scanning**: a type nothing names whose base or interface from the solution is named in `typeof` or a generic
     method's type argument is found by scanning there (SeederApi's `typeof(IScene<>)`), so the code at those sites is
     its caller (`ScanningStep`), usually startup, so the host's entry. A scene change used to widen
     (#8323, #8775); it now reaches SeederApi. Scanning by name or by an attribute isn't followed. Only a base code scans for counts, also for the shortcut to an interface's callers: until
     2026-12-11 any unnamed type implementing a solution interface with members reached that interface's callers, so the
     never-named `OrganizationConnection<T> : ITableObject<Guid>` reached every repository through `ITableObject.Id`
     (#7927: 652 routes, now 15).
     A type reflection could find (`CallerGraph.Discoverable`) whose bases nothing scans for comes from code that takes
     its assembly from a type (`typeof(Program).Assembly`, `.GetTypeInfo().Assembly`; `References.AssemblyTakenAsync`,
     2026-12-11): BenchmarkDotNet's `BenchmarkSwitcher.FromAssembly` finds MicroBenchmarks' `[MemoryDiagnoser]` classes
     that way, which widened #7228, #7569, #7898, #8328, #9142, #9168. Now `Program.Main [startup, MicroBenchmarks]`,
     a host with no e2e tests (labels call it "not a host").
   - Removed members are walked in the base solution; added and modified ones in the head solution.
   - **EF model configuration** (`Analysis/EfModel`: overrides of `DbContext.OnModelCreating`, implementations of
     `IEntityTypeConfiguration<T>.Configure`) runs once for the whole context, so walking up through it reached every
     route (#8915, #8933: 537 each). A statement there maps the entities it names, which matters to the code that
     queries or saves them: a member named in one has as callers the `DbSet`s of those entities (or of entities derived
     from them) and the navigation properties to them (`References.MappedByAsync`). A changed configuration method
     starts from what its added and removed statements map (removed ones bound speculatively in the new body). An
     `entity.HasIndex(...)` statement only matters to migrations, so it maps nothing; neither does an entity that no
     longer exists, nor `entity.Property(x => x.P)...` for a property P only one side of the change declares
     (`CallerGraph`'s `newProperties`, from a diff pass before tracing): queries just carry its new column along, and
     the code that uses P is traced itself, like an added SQL column (#9020: 338 false routes). A statement that names no entity with a `DbSet` (a convention loop, `ApplyConfigurationsFromAssembly`,
     an entity only used through `Set<T>()`) configures the whole model and falls back to the method itself.
   - **SQL** (`Analysis/SqlObjects`, `References.NamedInStringsAsync`): a changed `.sql` file's created or altered
     procedures, functions, views, tables and types, plus every object in the database project (`.sqlproj` folders)
     that uses them, transitively, are matched against bracketed or schema-qualified names in C# string literals
     (`"[dbo].[User_ReadById]"`, never a message's words). A template like `$"[{Schema}].[{Table}_Create]"` matches
     by its `_Create` suffix, and only on repositories of that table: a generic base's member becomes the member of
     `Repository<User, Guid>`, so only calls on user repositories reach it (#8108's `User_Create` reached 280 routes
     through every repository's `CreateAsync`). The members holding them are walked. A script that defines none of
     those (a data fix) is `untraced`; objects no C# names are `ignored`. Comments are stripped first: #8888's
     `AccessRequest` table names `AccessRule_DeleteById` in one, which made the table a user of the procedure (55 false routes).
   - A table or view change that **only adds columns** (the user's rule of 2026-12-14 in `LABELLING.md` too: a new
     column is new code) (every added line is a column: `[Name] TYPE` in a table,
     `[Name]`, `O.[Name]` or `... AS [Name]` in a select list; nothing removed, trailing commas ignored) reaches only
     the scripts that name a new column or INSERT/MERGE into the object; an UPDATE or DELETE of other columns can't
     tell (#8108: every revision-date bump writes `User`). A reader selecting every column hands the new one to C#,
     where only a property of its name receives it. When the PR adds that property, its change is traced; when code
     the PR didn't touch already has one (#8647's `OrganizationKeyId`), every reader counts (`References.NamedOutsideAsync`).
     Any other change (a type, a removed column, a constraint, a join) reaches every script that names the object.
   - A change whose only added or removed batches create **non-unique nonclustered indexes** is `ignored`
     (`SqlObjects.OnlyIndexes`, 2026-12-11): an index changes how fast a query runs, not what it returns. #8933's new
     index reached 520 routes through every procedure reading its table. A unique index can reject writes and a
     clustered one reorders the table, so those are traced; so is a `DROP INDEX`, which can't show what it dropped.
   - A **Migrator script** (a `.sql` file outside the database projects) that defines an object a changed
     database-project script in the same PR also defines only mirrors it: `ignored` as "mirrors a changed
     database-project script", and traced through the `src/Sql` change.
     A script's objects include those it drops and the tables it adds or removes an index on (`SqlObjects.Changed`,
     2026-12-11), so a Migrator `DROP PROCEDURE` of a procedure the PR deletes from `src/Sql`, or an index on a table
     whose script changes, mirrors it too (#7400, #8879, #7732 widened on them). A drop nothing mirrors reaches the C#
     that names the object.
6. **`Endpoints/Controllers`**: finds actions and builds routes **by name, not symbol identity** (`ControllerBase`,
   `HttpPost`, `Route`...). That way it works with unresolved MVC types and with the test stubs. Handles controller
   plus action template combining, `~/` and `/` overrides, `[controller]`/`[action]`/`[area]` tokens, the `Async`
   suffix, `[ActionName]`, inherited `[Route]`, and actions on abstract base controllers. A change to a controller
   type's own declaration seeds the actions of all its subclasses too. With no route template on either the action or
   the controller, it falls back to conventional `{controller}/{action}`, once for each bare `[HttpX]`, or `ANY`.

## SDK: sdk-internal's Rust (added 2026-12-10)

The same CLI traces bitwarden/sdk-internal: in a repo with a root `Cargo.toml`, `trace-route <base> [<head>]` lists the
**exports** (functions the clients call through wasm-bindgen, `[wasm]`, or UniFFI, `[uniffi]`) that can run the
changed Rust; `--routes <file|->` lists the exports that call given server routes (TraceRoute's JSON or route lines);
and a server trace with `--sdk <sdk-repo>` appends the exports calling the routes it found (JSON: `sdk`). Code is in
`Sdk/`; output in `Output/SdkOutput.cs` (JSON: `exports`, `hosts` = bindings affected as a whole, `entryPoints` =
binaries' `main`, `untraced`, `ignored`).

- **Methodologies, as on the C# side** (2026-12-10): every rule is a class in `Methodologies` (`RustSeeds`,
  `RustSteps`), sharing `TraceMethodology`, `Rules`, `--without` and the timings printed at the end.
  - *Seeds* (`Sdk/Seeds`, `RustSeedMethodology`) decide where a change starts and trace it on the `SdkTracer`; the
    first in list order that decides wins. A changed item: `MacroCall`, `ChangedItem`, `DropImpl`, `DynTraitImpl`
    (none deciding: added → ignored, outside shipped crates → ignored, else untraced). A whole file: `Imports` (every
    `.rs`), `Cargo`, `Toolchain`, `BindingPackaging`, `UniffiConfig` (none deciding: untraced). A changed export is
    reported as itself under `ChangedItem`. Route mode (`--routes`, `--sdk`) has no seed: its starts are the API
    operations, so its `needs` only list steps.
  - *Steps* (`Sdk/Steps`, `RustStepMethodology`) each find some of a symbol's callers (below); all run, none reads
    another's result. What they share per symbol (its users, trait impl, whether calls through the trait dispatch to
    it) is computed once in `RustStepContext`. `SdkTracer` caches the callers per symbol and tags each with its step.
  - Every export and entry point gets `needs` (in every path) and `uses` (in any path), by the same fixpoint as
    `CallerGraph.RulesOf`. `hosts` stay plain binding names. `--without` skips a seed (the next decides) and drops a
    step's callers.
  - The order steps return callers in decides which path a verbose chain shows and the order of `stopsAt`, not what
    is reached.
  - Benchmarked identical (35 tuning, 15 holdout PRs) at +2.6% time. The fixpoint first ran over SCIP symbols as
    dictionary keys: 200 ms of a 0.9 s trace on #1758 (six crate-wide Cargo walks of ~4,000 symbols, up to six passes).
    `SdkTracer.Trace` numbers symbols as it reaches them and runs it over arrays: 12 ms.

- **Names come from rust-analyzer**, not from us: `rust-analyzer scip` (stable toolchain's binary; the repo's pinned
  toolchain builds) writes a SCIP index of every definition (with its item's span) and reference, resolved through
  macros, traits and generics. `ScipIndex` is a hand-rolled protobuf reader (0.3 s for 60 MB). `SdkIndexer` caches it by
  commit under `~/.cache/trace-route/scip` (`$TRACE_ROUTE_CACHE`); a miss exports the commit with `git archive` and
  indexes it with every feature on, compiling build scripts and proc macros into one shared target folder. Cold: 50-150 s
  (CPU-bound, ~7 GB). Warm: ~1 s for a whole trace.
- **Only the base commit is indexed.** Rust only compiles if whatever named a removed or renamed item changed too, so
  the head's new code is only called by changes, which are traced themselves; removed and modified items are traced
  where they were. An added item is `ignored` ("whatever calls it changed too") unless it's an export (reported
  directly) or a `Drop` impl (it runs wherever its type's values die): code that compiled without a trait impl can't
  call it. Except an added method of an impl of a trait the base holds as `dyn` (`UnlockHandler`): changed code
  registers it, and it runs from the base's calls through the trait (`RustWorkspace.DynTraitMethods`; #1718).
- **`RustSource`** is a small lexer and item parser (fn, struct, enum, trait, impl with its trait and self type, mod,
  use, const, static, macro_rules, item-level macro calls, extern blocks; attributes, `pub`, spans). It matches 99% of
  SCIP's definitions; the rest are macro-generated. `RustDiff` compares items by kind and name (an impl by its whole
  header: keying `impl From<X> for E` by trait name made every later `From` impl look changed), ignoring comments and
  tests (`#[cfg(test)]`, `#[test]`, `tests/`). An impl, trait or module whose header or attributes changed changes all
  its members (`#[wasm_export]` added to an impl).
- **Callers**: the item around each reference (`Reference`: SCIP's innermost definition, so a field or
  variant; the parser's item when SCIP's span misses its attributes), outside tests and `use` declarations. A reference
  in an impl's header or attributes is used by every method of the impl (`ImplHeader`). Plus:
  - a field's or variant's type (`Container`): variants always; fields only of types that serialization or the FFI reads (derive
    serde/Tsify, uniffi or wasm attributes), so a service struct's private `Arc<dyn Repository>` field doesn't make
    every user of the service a caller of the repository;
  - for a trait impl method, when calls through the trait's method can reach it (`TraitDispatch`; `Dispatches`: a workspace trait held
    as `dyn` somewhere, or with this as its only non-test impl, so generic code `C: Trait` can only mean it): the
    trait's method, and nothing else. Concrete calls resolve to the impl's own method, so the trait method's callers
    are exactly the dynamic and generic ones. Adding the self type here too (as before 2026-12-10) reached every user
    of `IpcClientImpl` or `Client`: about 1,140 of 3,478 false exports on the tuning set.
  - otherwise the self type (`SelfType`; only a workspace type): `?`'s `From`, `.try_into()`, `Display`, generic helpers like
    `KeyStore::decrypt<T: Decryptable>` name no impl, so the method runs wherever its type is used. Plus calls from
    blanket adapters over the trait (`BlanketAdapter`) (`impl<H: RpcHandler> ErasedRpcHandler for H`), which erase the type behind
    another trait (held as `dyn`, so a handler runs from `JsIpcClient.start`). Other generic code isn't followed: it's
    called with other types too (following every generic caller: 487 more false, nothing more found).
  - Symbols outside the workspace (std's `String`, `Debug::fmt`) are never walked: their references are everywhere.
- **Proc macros can hide definitions.** `#[bitwarden_ffi::wasm_export]` on an impl leaves its methods without SCIP
  definitions (references in their bodies remain). `RustFile.Symbol` names them as rust-analyzer would
  (`module/impl#[Type]method().`, from the self type's symbol), so they're exports and callers again (#1229).
- **Test code**: `#[cfg(test)]`, `#[test]`, `tests/`, and `#[cfg(any(test, feature = "...test..."))]` test-support
  helpers, which the bindings don't enable (a fake `CryptoProvider` there made the real one look like one of two).
- **Exports** (`RustFile.Exports`): the functions of an inherent impl, and free functions (`pub` ones only for wasm:
  UniFFI's macro exports every `fn` it's given, #1802), marked `#[wasm_bindgen]` (also
  in `cfg_attr`), `#[bitwarden_ffi::wasm_export]` (wasm), or `#[uniffi::export]` (not `with_foreign` traits, which
  Swift/Kotlin implement). An item can carry both (`CryptoSyncHandlerClient`): one export per binding. Not `extern`
  blocks or `wasm_import`s (JavaScript that Rust calls). The walk continues past
  an export: UniFFI's wrappers in `bitwarden-uniffi` call the crates' wasm-exported clients.
- **Imports**: a name imported from a different path on each side rebinds the file's items that use it; other import
  edits only matter to code that changed with them (tracing every user of every name in a changed `use` group made
  #1721 reach every client).
- **Generated API clients**: OpenAPI Generator writes `/// VERB /template` over each trait method; `ApiOperations`
  keys them by host (crate `bitwarden-api-api` → `Api`, `-identity` → `Identity`), verb and template with parameter
  names, constraints and case dropped, the same key a server route gets. `#[automock]` claims the trait method's
  span, so its symbol is derived from the trait's (`FoldersApi#post().`), which only has references.
- **Hand-written requests** (2026-12-11): a URL formatted onto a generated client's `base_path`
  (`format!("{}/connect/token", identity_config.base_path)`, then `.post(url)`) in a non-test function is an operation
  of that function: host Identity when the base is the identity client's, else Api; verb from the first
  `.get(`/`.post(`/... after it. Login (`POST /connect/token`), send access tokens, attachment and Send file uploads
  are built that way; the generated clients don't cover them. Third parties' URLs (username forwarders) don't use a
  client's `base_path`.
- **From a server trace** (`--sdk`, or `--routes` with TraceRoute's JSON; `SdkAnalysis.Starts`, 2026-12-11): its
  routes, plus every operation of a host it selects whole (a startup entry: `hosts`), plus `POST /connect/token` for an
  IdentityServer entry of Identity (validators, grant validators, the profile service all run in the token
  request). Before, only `endpoints` went through, so a whole-host selection selected no SDK export: on the 250 tuning
  PRs, 2,955 of 3,372 missed exports (labels in `benchmark/sdk/server`). PAM's clients
  reach the server through minimal-API routes (see Pipeline), which the tool builds since the same day.
- **Non-Rust files**: `Cargo.toml`/`Cargo.lock` (`Cargo`): a dependency's version or features reach every item of the
  crates using it. In the lock file, a workspace crate is reached when a package in its closure is *replaced* (a
  version or source gone and a new one of that name). New packages, extra versions pulled in beside the old one, and
  versions dropped by feature unification don't reach it. Comparing whole closures reached everything above any new
  dependency (4158 false). Comparing a name's version list reached every user of `serdect` when one of its two versions
  went (#1802); package metadata, lints and dev-dependencies reach
  nothing; a build profile, `rust-toolchain.toml` or `.cargo/config.toml` reaches every export (`hosts`). Until
  2026-12-10 `.cargo/config.toml` was ignored as tooling (a hidden folder, like `.github`); no benchmark PR touches it. Packaging of
  the binding crates (`bitwarden-wasm-internal`, `bitwarden-uniffi`) reaches its binding. Tests, docs, CI, scripts and
  the e2e harnesses are `ignored`; anything else is `untraced`.
- **Benchmark**: `benchmark/sdk` (tuning) and `benchmark/sdk/holdout`, labelled blind from `benchmark/sdk/LABELLING.md`;
  `run.sh <sdk-repo> <out> benchmark/sdk` (no checkout needed). Labels use `Type.method  [wasm]`, and `*  [binding]`
  for every export of a binding.

## Decisions

- **`[Obsolete]` reaches nothing** (`ObsoleteSeed`, 2026-12-11): a member or declaration whose only change is adding,
  removing or editing `[Obsolete]` is `ignored`, since the attribute only changes compiler warnings. #7868 deprecated
  the base `ResponseModel` and reached 360 routes through every response model. A file whose usings changed is
  still traced (names may bind elsewhere), and so is a member that changes besides the attribute.
- **Constants listed by reflection** (`ReflectedFields`, 2026-12-10): a static field or constant reaches code that
  lists its type's fields (`typeof(T).GetFields`/`GetField`/`GetMembers`/`GetMember`). Before the server SDK's
  `[FlagKeyCollection]` (`FlagKey`), `FeatureFlagKeys.GetAllKeys` listed the flags that way: 3 silent misses and 2
  other misses of `GET /config`, 5 found and 0 false. Other `typeof(T)` uses don't read fields.
- **An action that only queues a job doesn't reach the job's changes** (the user's decision, 2026-12-10).
  `JobsController.RunJobAsync` calls `TriggerJobNowAsync<SendInvoicePriceMigrationJob>()`; its response doesn't depend
  on the job's code, and five labels listing the job left it out (#8873's label was changed to match). A rule for it
  (generic calls constrained to what the framework runs the type as) found 1 and added 12 false. Entry points don't
  step to their type (`StepContext.OwnerOfMember` is null for them), so nothing else reaches it.

- **Deleted routes are marked, not dropped** (the user's decision, 2026-12-11): removed code is walked in the base
  solution, so it can reach routes the head no longer serves. Those (`ImpactAnalyzer.DeletedRoutesAsync`) stay in
  `endpoints` with `deleted: true`, and the text says "(deleted: nothing to test)": CI must not run tests for them.
  Deleted means the base's controllers serve it, and in the head neither a controller nor a minimal-API mapping does
  (`MinimalApi.AllAsync`: #8605 moved `/alive` and `/now` to `MapGet`), and the host doesn't start calling a `Map*`
  method from outside the solution (or one that doesn't bind; `MinimalApi.ExternalMappersAsync`): #8134 and #8137 moved
  `/version` into WebEssentials' `MapVersionEndpoint`, which no source shows. A first cut checked controllers only and
  marked those 10 live routes deleted. A gone minimal-API route is never marked, so its tests still run. On the tuning
  set, 54 routes on 12 PRs are deleted, all checked against the server (endpoint removals: #8350, #8891, #8894...).
  Labels don't list deleted routes (54 lines removed) and `score.py` skips marked ones.
- **Quartz jobs reach nothing** (the user's decision, 2026-12-11, `LABELLING.md`): no endpoint runs a job, so a job's
  code and its registration select no tests. `QuartzJobNarrowing` drops every step from a job type to its callers (its
  registration, since Quartz resolves it, and so the registering startup, host-wide), and the type becomes an `ignored`
  dead end ("a Quartz job: no endpoint runs it"). A walk only gets there without passing the job's `Execute` entry (a
  property only reflection reads); otherwise the entry hid the startup already. `ServiceRegistrationSeed` skips a job's registration (`AddTransient<AliveJob>()`), so a change
  that only registers jobs is `ignored`. The job's own `Quartz job` entry is still reported; `score.py` doesn't score it.
- **Every route records the methodologies that found it** (2026-12-10, `Tracing/Rules`). Each step of the walk is
  tagged with the methodology that made it (`Call`, `Dispatch`, `Serializer`, `Registration`...), and each change's
  start with its seed (`ChangedMember`, `Sql`, `ProjectFile`...). The walk keeps every step, not just the first parent,
  and computes per member the methodologies *every* path takes (`needs`: without one, it isn't found) and those *any*
  path takes (`uses`), as a fixpoint (calls recurse). The JSON lists both per endpoint and entry point; `-v` prints
  them. A route several changes reach needs only what all of them need. Narrowings never appear on a path (they
  remove callers): `--without <ids>` switches any methodology off to measure it. So a benchmark can blame a false
  route on a methodology, and credit a found one.
- **Each rule of the trace is a methodology class** (2026-12-10, `Tracing/`, the user's design). Four kinds, each
  with `ShouldRun`/`Run` and an `Id` (the class name without `Seed`/`Step`/`Site`), a `Description`, and
  `Dependencies`: the methodologies of its kind whose *results it reads* (only steps have any). Precedence, which seed
  or site decides first and the order narrowings run in, is the order `Tracing/Methodologies` lists them in, not a
  dependency (2026-12-10: the old "runs after" dependencies on seeds and sites only restated the list).
  `Tracing/Methodologies` lists them all (adding one is a class and a line there), orders steps in tiers by their
  dependencies, rejects cycles and cross-kind dependencies, and gives each its `Index`, which is also its bit in
  `Rules` (64 at most; 62 with the SDK's).
  - **Seeds** (`ImpactAnalyzer.SeedAsync`): per change, in order; the first whose `RunAsync` returns a `SeedResult`
    (starts, ignored, or not traced) decides. The C# ones (`MemberSeed`) form one precedence chain:
    `ConstructorDependencies` → `EfConfiguration` → `ServiceRegistration` → `ControllerDeclaration` →
    `AttributeDeclaration` → `AddedInterface` → `TypeDeclaration` → `ChangedMember`. `--without` on a seed leaves
    its changes to the next one (`--without ServiceRegistration` walks a registration method host-wide, as before
    that rule).
  - **Steps** (`CallerGraph.FindCallersAsync`): per member, in tiers (each after every tier it depends on,
    concurrently within one). A step reads what its dependencies found through `StepContext`: `Results<T>()`,
    `FoundAny` (anything its dependencies found, transitively: "nothing else runs it"), `CalledInCode` (throws unless
    it depends on `CallSitesStep`). That's how the fallbacks (`Mentions` → `Scanning` → `RazorView`) and the "unless
    code calls it" rules (`Reflection`, `FrameworkArgument`, `Serializer`) say what they wait for.
  - **Sites** (`CallerGraph.CallersAtSitesAsync`): per place code names the member (`CallSitesStep`, `MentionsStep`),
    the first site methodology that takes it says whose code runs there: a registration's service, a derived type, a
    model holding it, an EF mapping, else the enclosing member as `Origin`, `AnyMention`, `Dispatch` or `Call`. So a
    call-site caller is tagged with its *site* methodology; `CallSites` itself never appears in `needs`/`uses`.
  - **Narrowings** (`CallerGraph.StepAsync`): per step from a node to a caller, in order: `PrepareAsync` per node
    (`ClosedWorld` fills its runtime types), `Run` per step (one may `Settle` it for the rest), `FilterAsync` over all
    a node's steps (`ParameterNarrowing`'s argument check).
  - `--without` drops a step or site methodology's steps *after* the callers are computed, so the fallbacks that wait
    for "nothing found" still see what it found (switching one off measures its edges, not a different cascade).
  - **`--show-filtered-out`** (2026-12-10, the user's design): precise about what the narrowings remove. A second,
    wider walk keeps the steps a narrowing would drop, tagged with it (`Step.FilteredOutBy`, set by
    `StepCandidate.FilterOut`), and goes on from them; the normal walk is untouched, so the selection is the same by
    construction. A filtered step adds its narrowing to `needs`/`uses` like any methodology. Routes and entry points
    only the wider walk reaches go in the JSON's `filteredOut` section with `filteredOutBy`: the narrowings every path
    needs, else those any path uses. When `ClosedWorld` is on and the open-world check would let the type through, the
    blame goes to `ClosedWorld`, not the narrowing that saw the empty runtime-type list. `score.py` counts, per
    narrowing, the expected routes it cut (recall it costs) and the false ones it removed. It costs a second walk.
  - `MethodologyTimings` times every run; the progress log ends with time, runs and finds (removals, for narrowings) per methodology. Times
    overlap (the walk is concurrent and caches are shared): it's time spent inside, not time added.
- **No MSBuildLocator.** Roslyn 5.x's `MSBuildWorkspace` runs an out-of-proc BuildHost. Loading the server's
  `.slnx` works without it.
- **Test projects aren't loaded by default**, so they're neither callers nor changes. They're matched by project file
  name (`.Test`, `.Tests`, `.IntegrationTest`...) or by a `test/`/`tests/` folder relative to the repo root. Nothing in
  a test project is a route. Scoping the *search* isn't enough: Roslyn's interface/override cascade runs over the whole
  `Solution` and compiles every project that references the changed one. Leaving them out of the load cut it from
  12 s to 7 s and saved about 3 s of search. Changes in test files are matched by path (`ProjectFilter.Contains`) and
  counted, not traced, and they're also kept out of the overlays.
- **Aspire app hosts aren't loaded either** (`ProjectFilter.IsAspireAppHost`: `Sdk="Aspire.AppHost.Sdk"`, an
  `<Sdk Name="Aspire.AppHost.Sdk">` element, or `<IsAspireHost>true`), not even with `--include-tests`. They only
  orchestrate local development: no endpoint, no business logic, nothing to select tests for. Their changes are
  counted like test changes, not traced. Detected from the project file rather than the name. In the server,
  `AppHost` also failed to load on every run (Aspire's ASPIRE010 warning under `TreatWarningsAsErrors`), which put a
  load failure in every PR's `untraced`.
- **Checked-in generated code is dropped after load**: any document whose leading comments carry `<auto-generated>`
  or `<autogenerated>`, the compiler's own convention. In the server that's EF migration designers and snapshots,
  about 60 MB, 15× the size of Core, which halved the search time. Build output under `obj/` is **kept**, because
  `GlobalUsings.g.cs` carries the same marker and dropping it breaks binding everywhere. A changed generated file that
  the overlay doesn't re-add is reported as Unknown.
- **Analyzers and source generators are dropped after load** (`SolutionLoader.WithoutGeneratedCodeAsync`). The search
  reads `Project.Documents`, never source-generated documents, so running the generators (Razor's above all) only
  cost compilation time: 2.5-4 s per PR (about 17%), with byte-identical JSON on six benchmark PRs. Razor views are
  covered by name instead (`References.ViewsNaming`).
- **Load time (~8.5 s of the run) is MSBuild's design-time builds.** Global properties don't move it
  (`BuildProjectReferences=false`, analyzer switches, `RestoreUseStaticGraphEvaluation`: all within noise).
- **The MSBuild load is cached** (`ProjectCache`, 2026-12-10) under `~/.cache/trace-route/solutions/`. Each project's
  options, references and document paths are rebuilt into an `AdhocWorkspace`. The key covers the project, props,
  targets, sln, lock and SDK files (by blob id), uncommitted project edits, the solution path, and the tool and runtime
  versions. Text always comes from disk. Documents that don't exist at save time are dropped (the server's `RustSdk`
  compiles a `NativeMethods.g.cs` that only its Rust build writes). Without that, the cache never hit. On #8834 a hit
  took 13 s down to 6.6 s, with byte-identical JSON. `--no-cache` bypasses it.
  - **Format 3: C# files come and go without a miss** (2026-12-10). The key used to include the C# file list, so every
    PR that added or deleted a file missed: 0 of 250 benchmark PRs hit. Now, on load, a deleted source leaves its
    project, and an added one joins every project whose folder globs it (under the folder, not `bin/`, `obj/` or a
    hidden folder; checked-in generated code still left out). A project that leaves out a C# file under its folder
    (`Compile Remove`, default items off) keeps it in `Excluded`; a file added to such a project is a miss, since it
    might be left out too. Files from outside the folder say nothing: every host project compiles the server SDK
    package's `HostBuilderExtensions.cs`, and counting those made every host project a miss.
  - Sources are listed under `git rev-parse --show-toplevel`, symlinks resolved like the solution's paths. From the
    path given (macOS's `/tmp` is `/private/tmp`) no added file matched a project and hits silently left them out: 27 of
    250 PRs lost routes until the benchmark diff caught it. Compare JSON against a no-cache run after touching this.
  - Benchmark (JOBS=4, empty cache at start): 36 of 250 tuning PRs and 29 of 50 holdout PRs hit, at a median 4-5 s
    against 13-14 s for a miss; output identical. Tuning PRs span more project-file changes, and each `-jobN` clone
    has its own solution path, so its own cache.
- **Unknown lines are plain `Class.Method`** (the user's spec). The text cuts "stops at" lists at five names; the
  `Impact` and the JSON keep them all. Change kinds, Unknown reasons ("nothing calls it: X, Y",
  "not traced: ...") and the "Dead ends" section only appear with `-v`.
- **Our own reference search instead of `SymbolFinder.FindReferencesAsync`.** Roslyn's cascade can't be switched off
  (`FindReferencesSearchOptions` is internal). It went from a record's `ToString` override to `object.ToString` and
  3,366 definitions, which took 42 s on its own and added 405 false routes. From a repository override it went to the
  open generic `IRepository<T,TId>`, which matches every repository. Our version binds only the matching names in the
  documents that contain them, then filters by contract and type-argument unification:
  - `object`/`ValueType`/`Enum` members are never contracts.
  - A type parameter or error type on either side unifies with anything.
  - Constructors are found through creation expressions, `base(...)`/`this(...)`, primary-constructor base types and
    attributes.
  - Operators and indexers fall back to Roslyn with the same filter, except user-defined conversions
    (`References.ConversionSitesAsync`, 2026-12-11): Roslyn doesn't find an implicit one, which is called without a name,
    so "no callers" widened (#7375, #8908: whole suites, now exactly their labels). Every expression's conversion is
    checked in the documents naming a solution type the operator converts between, or a member whose signature holds one
    (an argument or assignment converts there without naming it). A conversion inside a lambda in a document that names
    neither would be missed.
- **`SymbolIdentity`, not `SymbolEqualityComparer`, everywhere in the walk.** Roslyn can drop and rebuild a
  project's compilation, and then Core's symbols seen from Api are different objects. That made the interface-dispatch
  test fail about half the time under parallel test load. `SymbolFinder` hides this, but our own search can't. The
  comparison uses assembly name plus documentation ID. A nullable annotation isn't part of it: a `Thing?`
  navigation property mentions `Thing`. A lambda's or local function's documentation ID is only its type's (`M:E.`), so those are keyed by
  their member's key and their place among its functions (2026-12-11; a source position moved between the base and head
  solutions, and an added `using` made every factory lambda's parameter look rebound: #9025's helpers ran six hosts' suites): until then every handler lambda of a mapper was one walk node, and a mapper with
  three handlers through one class reported two routes (#8806, #8802, #8933, #9087: silent misses).
- **Files that are neither C# nor SQL are traced by path** (`ProjectFileSeed`, `MailTemplateSeed`), after
  `ChangeSet.NotShipped` drops what can't change the server: documentation, examples for developers to copy
  (`dev/secrets.json.example`, `.env.example`: 3 tuning PRs widened on them), repository tooling (any path starting
  with `.`: `.github/`, `.claude/`, `.gitignore`), anything under `test/`, the solution file, and `.mjml` mail sources
  (the `.hbs` built from them ships). A `.hbs` mail template reaches the code that names it, a string
  (`"AdminConsole.OrganizationInvite.XView"`, `"Layouts.Full.html"`) or a view model of its name (the `IMailer`
  convention); nothing naming it is `untraced`, since a computed name would be missed. The string match is a whole
  literal or a dotted segment of one (`References.NamedAsTextAsync`, 2026-12-11): it used the SQL name pattern, which
  only matches bracketed or dotted names, so the bare `"OrganizationUserConfirmed"` of `AddMessageContentAsync` was
  missed and #8131 and #8203 widened. Anything else in a loaded
  project (`.csproj`, `packages.lock.json`, `appsettings*.json`, `.cshtml`, fixtures) reaches the `Main` of every
  executable that is or includes the project (`Analysis/Hosts`): a startup entry, so `hosts`-wide. None of them
  includes it: `ignored`. Outside every project (`global.json`): `untraced`.
  Project and lock files that ship come with their text (`ChangeSet.IsBuildFile`; a test project's are still `ignored` as
  test code: sending them to tracing made #8766's new test project `untraced`) for `ProjectReferencesSeed` (2026-12-11, the
  user's decision, `LABELLING.md`): a `.csproj` change that only adds or removes `ProjectReference`, `PackageReference`,
  `FrameworkReference` or `InternalsVisibleTo` items, or comments, is `ignored` (a reference only loads code when
  something calls it, and that code is traced); a `packages.lock.json` reaches its own executable only when a package it
  had resolves to another version (the same rule as `Cargo.lock`'s), and a library's lock file is `ignored`, since each
  executable's lock file lists what it runs. Anything else (a version, a property, the `Sdk`) stays host-wide. Before,
  13 tuning PRs selected about half of every suite for a new library reference (#7853, #7976, #7983, #8066, #8969).
  A `Directory.Build.props`/`.targets` is the project file of every loaded project under its folder (`Hosts.ProjectsOf`),
  and a project or `Directory.Build` file that only changes build-only properties (which warnings fail the build,
  restore and audit settings: `ProjectReferencesSeed.BuildOnly`) is `ignored` (2026-12-11, #7868: a
  `WarningsNotAsErrors` line, whole suite to 2%). Until then a `Directory.Build.props` was `untraced` ("in no
  project") and widened. A new project's `.csproj` and lock file stay host-wide (#8066).
  Not handled: a package added with code that runs uncalled (a source generator's `[ModuleInitializer]`, a hosting
  startup assembly, MSBuild targets); the server has none. The server
  pins package versions in each `.csproj`, so a Renovate bump is a project file change; there's no
  `Directory.Packages.props` to map package by package.
- **The JSON never drops a gap** (`Output/JsonReport`). `untraced` gets: non-C# files outside any project, C# files whose sides
  couldn't be reconstructed, every project load failure (all of them, not just the first), each change's "no callers"
  or "not traced" reason, *all* its dead ends (`stopsAt`, uncut, also for changes that did reach a route, since a
  dead end at middleware is a missing path), and walks cut off by `--max-depth` (the walk used to stop there
  silently). A change with no C# still writes the JSON. Startup entries go to `hosts`; the other entry kinds to `entryPoints`.
- **Entry points are recognised by name**, like controllers, and the walk goes on past them. A minimal-API mapper is
  reported as the method that calls `MapGet`/`MapPost`/..., without its route templates, when the walk reaches it
  other than through a handler lambda (a method-group handler, the mapper's own code).
- **Minimal-API routes** (`Endpoints/MinimalApi`, `MinimalApiSite`, 2026-12-11): code in a handler lambda passed to
  `MapGet`/`MapPost`/`MapPut`/`MapDelete`/`MapPatch` reaches the lambda, which is a route like an action (and a walk
  root). The walk goes on to the method around it (`MinimalApiMapperStep`), the `[minimal API]` entry that maps it, as it
  goes on past an action: most labels list the mapper too (46 of 63). A mapper reached any other way (it changed, or
  code it runs while mapping did: `WithPamDefaults`' endpoint filters, #8118) selects every route it maps
  (`MinimalApi.RoutesMappedByAsync`: its `MapGet`/... calls, whatever the handler, and those of the solution's mapping
  methods it calls, 8 deep; a mapper that maps nothing and returns its `RouteGroupBuilder`, like
  `MapOrganizationScopedGroup`, is a group factory: the routes are those its calling mappers map, #9087's 6 silent
  misses); each route's prefixes come from all its builder's origins, not only this mapper's, so a
  filter on one group selects its sibling groups' routes too (`Hit.OnlyThroughHandlers` tells the two apart). Its template is the call's, after the `MapGroup` prefixes of the
  builder it's called on, followed back through locals, calls that return their receiver (`.WithPamDefaults()`), and
  the callers of a method that takes the builder as a parameter (`IInvocationOperation` puts an extension's receiver
  first), up to 8 calls; the host is the project where that chain starts (`Api`'s startup maps PAM's library
  endpoints). When some chain starts in an executable, those starting in a library are dropped: PAM also maps its
  endpoints for the offline OpenAPI generator (`AddOpenApiEndpointDataSource(endpoints => endpoints.MapPamEndpoints())`),
  which gave every route a second, `[Pam]` copy (#8118). Before, PAM's routes were one `[minimal API, Pam]` entry per mapper, and 571 `minimal-api` label lines
  on 63 of 400 tuning PRs were only counted (`score.py` now scores them as routes). The SDK's PAM clients reach the
  server only through these routes.

- **`ignored` is a claim the code can't run in production, so it's narrow** (2026-12-09). Dead code is only an
  ordinary method no production code calls (tests aren't loaded, so test-only code is dead) and no Razor view names.
  Reflection by method name, `dynamic` and string dispatch would defeat it; the server has none outside tests. Static
  fields and properties nothing reads are ignored too (a new feature-flag constant): `FeatureFlagKeys` is read by
  reflection, but taking its type's uses as callers would reach every flag check. EF migrations are ignored because
  `src/Sql` defines the schema the endpoints run on. So are model snapshots (`: ModelSnapshot`), which are generated,
  so not loaded. Documentation, repository tooling, test files and the solution file are ignored (see
  `ChangeSet.NotShipped`), and so is a type that nothing names and reflection has nothing to find by. Everything
  else that isn't traced is `untraced`.
- **Constructor rule (2026-12-10):** labels don't count dependency-only constructor changes, and neither does the
  tool (see Implicit callers). Every label was brought in line with it on 2026-12-10, with a `# changed` note.

## Litmus test (2026-12-08)

server branch `ac/pm-45112/restore-staged-user-no-seat`, `trace-route 9d80643f60 HEAD`:
3 changed members in `RestoreOrganizationUserCommand`, 6 routes (4 Api, 2 Scim). Originally it took **27 s**: 12 s to
load 89 projects and 14 s for the first trace. Skipping tests and generated code brought it to 15.6 s: 7.7 s to load
47 projects, 0.5 s to drop 526 generated files, and 7.2 s to trace. The own reference search brought it to
**12.5 s**. The output is byte-identical throughout. A grep cross-check found exactly the 6 call sites, so there were
no misses and no false positives. That includes SCIM PATCH, which goes through `PatchUserCommand`.

## Performance notes (2026-12-10: the 20-second pass)

Goal: a whole trace in under 20 s, cold and warm, on an M-series Mac (14 cores). Measured per PR in CI mode, serially,
same JSON before and after each step:

| PR | Before (no cache) | Now, no cache | Now, cache hit |
|---|---|---|---|
| #8834 (7 changes) | 13 s | 10.6 s | 4.1 s |
| #8836 (11 changes) | 12.5 s | 11.3 s | 3.9 s |
| #8915 | 16.6 s | 13.0 s | 6.2 s |
| #8750 (56 files) | 28.8 s | 15.2 s | 9.3 s (6.6 s as the R2R tool) |

On all 170 tuning PRs (serial, each with its commit checked out and restored), the slowest PR went from 40 s to 12 s
and the median from about 16 s to 9 s. Every PR scores exactly as before
(`benchmark/results/2026-12-10-tuning-perf.tsv`).

What moved it, biggest first:
- **Server GC** (`<ServerGarbageCollection>`): the trace is parallel Roslyn searches, all allocating. Workstation GC
  serialized them: #8750's warm run went from 12.5 s to 6.6 s. Concurrent GC off, a 256 MB gen0 budget, and DATAS off
  add nothing beside it (each alone: 0.5-3 s).
- **The project cache** (`ProjectCache`, see Decisions): MSBuild's 7-9 s becomes 1.4 s, including process start and
  the git calls for the key. The key is the repo's project state, not the commit, so consecutive PRs that don't touch
  project files share an entry (#8750 hit #8915's).
- **One git process per side** for the changed files and overlays (`Git.ReadFiles`, `cat-file --batch`). A `git show`
  per file costs 60-80 ms in the server repo; #8750 spent 9.5 s on that, now 0.4 s. `ReadFiles` strips a BOM as
  the `StreamReader` did, so texts are identical.
- **ReadyToRun**: Roslyn's NuGet assemblies are IL only, so every run JITs ~17 MB. The tool package is now one package
  per platform (`RuntimeIdentifiers` osx-arm64, linux-x64, plus a portable `any`) with `PublishReadyToRun`: 1.5-3 s less
  per run. `benchmark/run.sh` times a ReadyToRun publish for the same reason. A plain `dotnet build` or `dotnet run`
  isn't precompiled.

Tried and not worth it, or not possible:
- `TieredPGO` off, `TieredCompilation` off, `TC_QuickJitForLoops` off: within noise, or slower.
- **Native AOT**: not tried. Roslyn's workspaces compose their services with MEF (`System.Composition`, reflection
  over attributes), which trimming breaks, and MSBuildWorkspace runs its build host as a separate .NET process anyway.
  ReadyToRun gets most of the startup gain without either problem.
- **.NET 11**: not installed (only rust-analyzer installs were allowed); untested.
- rust-analyzer's `--exclude-vendored-libraries`: same index, same time (it's about `vendor/`, not dependencies).
  A cold SDK index stays 40-60 s, all in rust-analyzer; after that, a trace is about 1 s. In CI, index `main` ahead of
  time (any run of the tool on a commit caches its index).
- MSBuild's own load (uncached) is still 8-9 s: global properties don't move it (2026-12-09).

## Performance notes (2026-12-09, CI mode)

- **Measure in CI mode.** In CI the checkout *is* the head commit, so the head overlay is empty and only removed
  members compile a second (base) solution. `benchmark/run.sh` now checks out each PR's commit; the old runs, which
  overlaid PRs on a later `main`, overstated times 2-3× (#8836: 64 s then, 21 s in CI mode).
- Phase timings go to stderr (`loaded in`, `Done in`). On #8836 (11 changes): MSBuild open 7.2 s, generated-file
  check 1.1 s, everything before tracing about 9.5 s; tracing 6 s.
- **Changes are traced concurrently, and each walk expands a whole level at once** (`Task.WhenAll`), with
  `Lazy<Task>` caches so concurrent walks share searches. Tracing went from 9 s to 6 s on #8836, output identical.
- **The generated-code check reads 4 KB of each file from disk**, not the whole text through Roslyn.
- Not done: a binlog-based load (the CI build can't add `-bl`), loading fewer projects (only 5 of 46 aren't
  referenced by a web host), stripping generators.

## Performance notes (measured 2026-12-08 on the litmus)

- The call-graph walk itself is tiny: 5 nodes and 8 `FindReferencesAsync` calls. Repeating it takes 0.05 s. The first
  search pays for Roslyn compiling projects and building its indexes. After that, everything is cache hits.
- Not done yet, but measured:
  - Stripping analyzer/generator references (`WithProjectAnalyzerReferences`) saves about 3 s. The cost is losing
    edges that only exist in generated code.
  - Caching the loaded project structure and rebuilding the `Solution` in an `AdhocWorkspace` takes 0.05 s instead
    of the MSBuild load, with the same walk.
- Tried and not worth it:
  - Pre-compiling projects in parallel: Roslyn's search already parallelises.
  - `OpenProjectAsync` per project: 21 s, because it loses the solution's batching.
  - Scoping `FindDerivedClassesAsync`: about 0 s either way.

## Benchmark history

`benchmark/` (100 server PRs, labels and scores in its README) drove most of the design. What each round found:
- **Draw 1** (labels checked against the tool): Roslyn's reference cascade (own search), bare `[HttpX]` conventional
  routes, base-controller declarations, silent dead ends. All fixed.
- **Draws 2-4** (blind): the walk stopped at the first action (#8898, #8956: 22 routes; it now continues), attribute
  usages as callers (#8994), `this`-dispatch on any subtype (#9022: 29 false routes; receivers now narrow), any
  member of an entry type counted as an entry (only framework-called members do now), no middleware kind (added).
- **Draws 5-10** (blind, constructor/binding/SQL paths count): implicit callers and SQL made recall hold, but
  over-reached on schema PRs (#8108, #8158: 500+ false routes each; the origins rule, `{Table}` narrowing,
  added-column narrowing and Migrator mirrors), and on interface receivers (#8349: 108; closed-world narrowing).
- **CI-mode iteration on all 100** (routes 1753/119/3110 to 1823/49/1682, silent misses 20 to 0, median 15 s to
  12 s): EF model configuration reached every route through the context (#8915, #8933, #9020: 520-580 each; now the
  mapped entities' `DbSet`s), a SQL comment made a table a procedure's user (#8888), a new view column that untouched
  code already has a property for reaches every reader (#8647: 41 misses), framework generic bases' type arguments
  (handlers nothing names), `using` changes rebinding names, interfaces added to a declaration, and dropping source
  generators (-17% time). Left: #8108's `User.UserKeyId` (232 false: a property no code reads reaches every `User`
  origin) and framework-internal paths (Identity's `UserManager`, read from its IL since 2026-12-11: `FrameworkIlStep`), which host-wide entries cover.

- **Widening on all 100** (32 PRs to 0, routes unchanged at 1823/49, false 1682 to 1640): every untraced change
  was looked at. Dead types (unused requests and requirements) are ignored, scanned types come from the scanning
  code, non-code files are ignored or traced by path to their executables, `[NonAction]` helpers and controller
  types map to actions, and added interfaces walk properties rather than accessors. A first cut ran the mention
  fallback before the implicit callers and lost 51 routes (#8802, #8647); ActionsOnAsync first counted ASP.NET's
  `Controller.Dispose` as an inherited action (#8647: 110 false routes).

- **Methodologies, cache, flags** (2026-12-10, 250 tuning + 50 holdout PRs, rows in `benchmark/README.md`): the
  methodology refactor scored identically; the cache, once its key stopped covering the C# file list, hit on 65 of
  300 PRs at a third of the time, but its first two cuts were wrong in ways only a JSON diff against a no-cache run
  showed (added files dropped, then host projects never hitting). `JOBS=6` is no faster than 4 on this 36 GB machine.
  `--show-filtered-out` showed the narrowings cut no expected route; `FlagKey` found 11 routes with none false.

- **Draw 14 and holdout g** (2026-12-11, 100 + 50 PRs merged 2026-04 to 2026-12; the old holdout e-f joined tuning, so
  400 tuning PRs; rows in `benchmark/README.md`). First blind score: routes 1344/57/4079, widen on 5. What it found,
  and what was added for it, judged by expected gain, cost and how specific to the server it is: minimal-API routes
  (571 label lines unscored before; general), handler lambdas merged into one walk node (`SymbolIdentity`, a real bug;
  a first fix by source position made 21 PRs select half the suite, since positions move between base and head),
  AutoMapper profiles (6 widening PRs; AutoMapper is common), Migrator drops and index scripts (3 widening; the server's
  own layout), `.example` files (3; general), parameterless or `[JsonConstructor]` constructors (#7845; general),
  deserialization writing properties (#8538; general), `ServiceDescriptor`/`if` registrations (#7959, #7617; general).
  Not done, each one or two PRs: `TimeProvider` and other framework registrations (#7302), `Repository.UpsertAsync`
  reaching every repository for a new entity (#8427: 484 false; cut since), implicit operators (done since), exception constructors (#8087),
  `GlobalSettings` readers (#9142), a property no code reads reaching every origin of its type (#8164), moved types
  (#8637). #9087's 6 silent misses were a group factory (fixed). Four labels were wrong (#8002, #7816: routes their
  code doesn't reach; #7985, #8343: no startup for an `IAuthorizationHandler` registration) and were changed. Silent
  misses left (tuning): #7927 (2, conditional `[JsonIgnore]`, see Open) and #7113 (1, a new enum value reaching actions
  that bind the enum).
  SDK end to end on those outputs: recall 100% (6457/0/7749), mean 18% of exports.
  A blind relabel of 30 random draw-14 PRs, adjudicated from the code: the labels missed about 3% of items (20 on 5
  PRs, all fan-outs the labeller stopped short of; the tool found every one) and listed none wrongly, so a "false"
  route is sometimes a label miss. Open in the brief: a library calling back into the solution (the flag SDK's
  `IContextBuilder`, `IHttpClientFactory` handler setup): host-wide startup or the code that triggers the library.
Open, most costly first:
- **Razor views** (out of scope for now, the user's decision of 2026-12-11: the e2e work targets API endpoints, not
  Admin's or Sso's pages) reach their host's whole suite. Measured then: 88 of 250 tuning PRs select Admin's or Sso's
  suite only through a view, 90 of 99 such entries because a view *links* to an action (`asp-action`), which
  `RazorViewStep` no longer follows (2026-12-11); 12 PRs change a `.cshtml`, 5 of them a `_Layout`. Before: a changed `.cshtml`, and a member only a view names. Views could
  map to the actions that render them (`Views/{Controller}/{Action}.cshtml`, `View("Name")`); partials and layouts
  would stay host-wide.
- **Settings**: an `appsettings*.json` change is host-wide. Its keys could map to the settings properties they bind
  (`globalSettings:x:y` to `GlobalSettings.X.Y`) and be traced from their readers.
- **`Controllers.IsAction`** counts any public method on a controller, helpers included, so a helper shows up as a
  route next to the real action that calls it. `[NonAction]` is honoured, also on an overridden base method
  (`Controller.OnActionExecuting`), as MVC does.
- **Minimal-API handlers passed as method groups** (`group.MapGet("", Handler.Get)`) stay their mapper's entry.
- **Hosts of library-declared entries**: a `Pam` job or mapper is labelled `Pam`, not the host that maps it (`Api`).
- **Keyed dispatch over-approximates** (#9021: `SavePolicyCommand` reaches every policy handler). Accepted: static.
- **Signature changes** show as a removed member plus an added one.

## Known limitations

- **Routes come from controllers and minimal-API handler lambdas.** Quartz jobs, hosted services, IdentityServer, SignalR hubs,
  middleware and startup are reported as entry points, without routes. Queue processors and CLI commands aren't
  recognised: CLI commands reach their type's uses (usually `Program`), queue handlers stay `untraced` dead ends.
- **Missing edges:** reflection by name, string dispatch, `dynamic`, code inside Razor views (a member only a view
  names reaches its host's `Main`, not the view's action; one that code calls too is only traced through code).
  Implicit callers over-approximate instead: a framework callback reaches every use of its type, which for a
  framework-resolved service is its startup registration, so the host is `hosts`-wide.
- **Files that are neither C# nor SQL** reach every executable that includes their project (see Decisions), except
  mail templates; outside any project they're `untraced`.
- **Project structure changes aren't modelled**: new or removed projects, `.csproj` edits. New files join the project
  whose folder contains them.
- **Overload display:** overloads share a `Class.Method` label.
- **SQL bridging is textual.** A procedure name built at run time beyond the `{Table}_Suffix` template isn't found;
  then the object is `ignored` as "no C# names it". A table change reaches every procedure that mentions the table,
  unless it only adds columns. An added column that an *existing* property already has the name of starts being
  filled by every `SELECT *` reader, which isn't traced.
- **`{Table}` templates assume the table is the entity type's name** (`Repository<T, TId>.Table = typeof(T).Name`).
  No server repository passes `table:` to the base today; one that did, with another name, would lose its routes.
- **Diff mode** overlays only the diff's files, so if the working tree has drifted elsewhere, the graph is the drifted one.
- **Hand-written code that uses checked-in generated types** binds less well, because those documents are dropped.
  That's fine for EF snapshots, which nothing references by name, but not for something like `NativeMethods.g.cs`.
- **Test detection runs before loading**, so a test project nested inside a non-test project's folder would still be
  matched by path. Its files count as test changes.

## Gotchas

- The filtered solution lives in a temp directory, so `$(SolutionDir)` points there while loading. The server doesn't
  use it. A repo that does would load differently. Only a solution of nothing but C# projects, with `--include-tests`,
  opens the real file.
- **Only `.csproj` projects are loaded.** The server's `Sql.sqlproj` used to fail to load on every run ("not
  associated with a language"), which in the JSON made every PR untraced. SQL changes are reported per file instead.
- `git merge-base main HEAD` with a stale local `main` can pull in hundreds of files. Use `origin/main` or the
  branch's real base. The first litmus attempt traced 626 files by mistake.
- In tests, the head solution must be overlaid (`SolutionLoader.Apply`). The analyzer reads each side from its
  solution's documents and only falls back to the `FileChange` text for files outside the solution.
- **A project's types can reach another project as retargeting symbols.** When tests run in parallel and share one
  set of framework references, Roslyn sometimes gives Api's compilation a `RetargetingAssemblySymbol` for Core. Its
  locations stay in source, but its attributes lose `ApplicationSyntaxReference`, so `Controllers.Template`'s
  syntax fallback for an attribute whose type didn't bind finds nothing. `BaseControllerDeclarationChange_...` lost
  its `[Route("billing")]` prefix in about half of full-suite runs because Core couldn't see the MVC stubs. The test
  helper now puts the stubs in Core, as in a real server. Bound attributes keep their arguments through retargeting.
  Don't compare a symbol from one project's compilation with `==` against one from another's.
