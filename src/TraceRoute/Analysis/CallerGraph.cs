using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using TraceRoute.Endpoints;
using TraceRoute.Tracing;

namespace TraceRoute.Analysis;

/// <param name="Chain">The call path from the root, the action or entry point the walk reached (first), down to the changed member (last).</param>
/// <param name="Needs">The rules every path from the changed member to the root takes: without one of them, the walk wouldn't find it.</param>
/// <param name="Uses">The rules any path takes.</param>
/// <param name="OnlyThroughHandlers">Every step to this root came from a minimal-API handler lambda it maps (see <see cref="MinimalApi"/>).</param>
public sealed record Hit(IReadOnlyList<ISymbol> Chain, Rules Needs, Rules Uses, bool OnlyThroughHandlers = false)
{
    public ISymbol Root => Chain[0];
}

/// <param name="Actions">Controller actions that reach the member.</param>
/// <param name="EntryPoints">Other entry points that reach it (see <see cref="EntryPoint"/>).</param>
/// <param name="DeadEnds">Callers nothing calls that aren't actions or entry points: where the walk ran out.</param>
/// <param name="DepthLimited">The walk stopped somewhere because it hit the maximum depth, not because it ran out of callers.</param>
/// <param name="FilteredOut">With <c>--show-filtered-out</c>: the actions and entry points only steps a narrowing filtered out reach.</param>
public sealed record Reach(IReadOnlyList<Hit> Actions, IReadOnlyList<Hit> EntryPoints, IReadOnlyList<DeadEnd> DeadEnds, bool DepthLimited, FilteredOut? FilteredOut = null);

/// <summary>What only steps a narrowing filtered out reach: each hit's <see cref="Hit.Needs"/> and <see cref="Hit.Uses"/> include those narrowings.</summary>
public sealed record FilteredOut(IReadOnlyList<Hit> Actions, IReadOnlyList<Hit> EntryPoints);

/// <param name="Reason">Why nothing reaches it, e.g. "nothing calls it" or "named in a Razor view".</param>
/// <param name="Ignored">It provably can't run in production (dead code), so it's no gap in the trace.</param>
public sealed record DeadEnd(ISymbol Symbol, string Reason, bool Ignored);

/// <summary>
/// Walks references backwards from a member to the controller actions and other entry points that can reach it. A
/// call through an interface or a base class counts when it can dispatch to the member, so DI-resolved services are
/// followed, but a call to the same contract on an unrelated type (another repository, <c>object.ToString</c>) isn't.
/// What counts as a caller is up to the step methodologies (see <see cref="StepMethodology"/>), whose code is at a call
/// site up to the site methodologies (<see cref="SiteMethodology"/>), and which steps lead where up to the narrowings
/// (<see cref="NarrowingMethodology"/>). The graph runs them in the order <see cref="Methodologies"/> gives, times them,
/// and tags every step with the methodology that made it.
/// </summary>
/// <param name="newProperties">The properties (<c>Type.Name</c>) only this side of the change declares.</param>
/// <param name="without">Methodologies switched off, to measure what they find or remove (<c>--without</c>). They still
/// run, so what runs when nothing else finds callers is unchanged; only their steps are dropped.</param>
/// <param name="showFilteredOut">
/// Also walk again keeping what narrowings filter out (<c>--show-filtered-out</c>), to report what only that reaches. The
/// walk itself, and so the reach, is the same either way.
/// </param>
public sealed class CallerGraph(
    Solution solution, IReadOnlySet<string>? newProperties = null, Rules without = default, MethodologyTimings? timings = null, bool showFilteredOut = false)
{
    readonly ConcurrentDictionary<ISymbol, Lazy<Task<IReadOnlyList<Caller>>>> _callers = new(SymbolIdentity.Instance);
    readonly ConcurrentDictionary<ISymbol, Lazy<Task<IReadOnlyList<ISymbol>>>> _decorated = new(SymbolIdentity.Instance);
    readonly ConcurrentDictionary<ISymbol, Lazy<Task<IReadOnlyList<INamedTypeSymbol>?>>> _runtimeTypes = new(SymbolIdentity.Instance);
    readonly ConcurrentDictionary<(ISymbol, int), Lazy<Task<IReadOnlyList<Argument>>>> _arguments = new(new ParameterKeyComparer());

    public Solution Solution => solution;

    public References References { get; } = new(solution, newProperties ?? new HashSet<string>());

    public Hosts Hosts { get; } = new(solution);

    /// <summary>The framework's own calls, read from its IL (see <see cref="Analysis.FrameworkIl"/>).</summary>
    public FrameworkIl FrameworkIl => field ??= new(solution.Projects.SelectMany(p => p.MetadataReferences).OfType<PortableExecutableReference>()
        .Select(r => r.FilePath).OfType<string>().Distinct());

    public Serializers Serializers => field ??= new(References);

    public AutoMapperMaps AutoMapperMaps => field ??= new(solution, References);

    public MethodologyTimings Timings { get; } = timings ?? new();

    /// <summary>
    /// A breadth-first walk up the callers. Each level's callers are searched concurrently, then claimed in order, so
    /// the result is deterministic. Each step remembers which type the code runs as (see <see cref="WalkNode"/>), and every
    /// step is kept with the rule that made it, so each hit knows which rules its paths need and use.
    /// </summary>
    public async Task<Reach> FindReachAsync(ISymbol start, int maxDepth, CancellationToken ct)
    {
        var reach = await WalkAsync(start, maxDepth, keepFilteredOut: false, ct);
        if (!showFilteredOut)
        {
            return reach;
        }
        var wider = await WalkAsync(start, maxDepth, keepFilteredOut: true, ct);
        var reached = reach.Actions.Concat(reach.EntryPoints).Select(h => h.Root).ToHashSet(SymbolIdentity.Instance);
        return reach with
        {
            FilteredOut = new([.. wider.Actions.Where(h => !reached.Contains(h.Root))], [.. wider.EntryPoints.Where(h => !reached.Contains(h.Root))]),
        };
    }

    async Task<Reach> WalkAsync(ISymbol start, int maxDepth, bool keepFilteredOut, CancellationToken ct)
    {
        var first = new WalkNode(start, start is { IsStatic: false, ContainingType: { } owner } and not INamedTypeSymbol ? owner : null);
        var parents = new Dictionary<WalkNode, WalkNode?>(WalkNode.Comparer) { [first] = null };
        var steps = new Dictionary<WalkNode, List<(WalkNode From, Step Step)>>(WalkNode.Comparer);
        var reported = new HashSet<ISymbol>(SymbolIdentity.Instance);
        List<WalkNode> actions = [];
        List<DeadEnd> deadEnds = [];
        var depthLimited = false;

        List<WalkNode> level = [first];
        for (var depth = 0; level.Count > 0; depth++)
        {
            // Actions are recorded, but the walk goes on past them, as past entry points (see EntryPointsOf): code can call
            // them too (deprecated aliases, wrappers).
            actions.AddRange(level.Where(n => reported.Add(n.Symbol) && (Controllers.IsAction(n.Symbol) || MinimalApi.IsHandler(n.Symbol))));
            if (depth >= maxDepth)
            {
                depthLimited = true;
                break;
            }

            var callers = await Task.WhenAll(level.Select(node => CallersAsync(node.Symbol, ct)));
            var stepped = await Task.WhenAll(level.Zip(callers).Select(n => StepAsync(n.First, n.Second, keepFilteredOut, ct)));
            var next = new List<WalkNode>();
            foreach (var ((node, found), toCallers) in level.Zip(callers).Zip(stepped))
            {
                if (found.Count == 0 && !IsRoot(node.Symbol))
                {
                    deadEnds.Add(DeadEndOf(node.Symbol));
                }
                else if (toCallers.Count == 0 && node.Symbol is INamedTypeSymbol type && EntryPoint.IsQuartzJob(type)) // QuartzJobNarrowing
                {
                    deadEnds.Add(new(node.Symbol, "a Quartz job: no endpoint runs it", Ignored: true));
                }
                foreach (var step in toCallers)
                {
                    (CollectionsMarshal.GetValueRefOrAddDefault(steps, step.Node, out _) ??= []).Add((node, step));
                    if (parents.TryAdd(step.Node, node))
                    {
                        next.Add(step.Node);
                    }
                }
            }
            level = next;
        }

        var (needs, uses) = RulesOf(first, parents.Keys, steps);
        var direct = EntryPointsOf(first, steps);
        Hit HitAt(WalkNode node, Dictionary<WalkNode, WalkNode?> path) => new(PathFrom(node, path), needs[node.Symbol], uses[node.Symbol],
            steps.TryGetValue(node, out var from) && from.All(f => MinimalApi.IsHandler(f.From.Symbol)));
        return new Reach(
            [.. actions.Select(n => HitAt(n, parents))],
            [.. direct.Keys.Where(n => EntryPoint.Kind(n.Symbol) is not null).DistinctBy(n => n.Symbol, SymbolIdentity.Instance).Select(n => HitAt(n, direct))],
            deadEnds, depthLimited);
    }

    /// <summary>
    /// The nodes some path from <paramref name="first"/> reaches without passing an entry point, each with its parent on
    /// such a path. An entry point every path reaches through another one is that entry (<c>BaseJob.Execute</c> behind a
    /// job's <c>ExecuteJobAsync</c>), but one a path also reaches on its own is its own: asking only the first path found
    /// hid Identity's startup behind a hosted service's (#8232).
    /// </summary>
    static Dictionary<WalkNode, WalkNode?> EntryPointsOf(WalkNode first, Dictionary<WalkNode, List<(WalkNode From, Step Step)>> steps)
    {
        var callers = steps.SelectMany(s => s.Value.Select(v => (v.From, Caller: s.Key))).ToLookup(e => e.From, e => e.Caller, WalkNode.Comparer);
        var parents = new Dictionary<WalkNode, WalkNode?>(WalkNode.Comparer) { [first] = null };
        var queue = new Queue<WalkNode>([first]);
        while (queue.TryDequeue(out var node))
        {
            if (EntryPoint.Kind(node.Symbol) is not null)
            {
                continue;
            }
            foreach (var caller in callers[node].Where(c => parents.TryAdd(c, node)))
            {
                queue.Enqueue(caller);
            }
        }
        return parents;
    }

    /// <summary>
    /// The nodes the steps from <paramref name="from"/> to its callers lead to, after the narrowings: each prepares the
    /// node, then runs on each step in order, then filters the steps together.
    /// </summary>
    async Task<List<Step>> StepAsync(WalkNode from, IReadOnlyList<Caller> callers, bool keepFilteredOut, CancellationToken ct)
    {
        var narrowings = Methodologies.Narrowings.Where(n => !without.Has(n)).ToList();
        var prepared = new PreparedNode(from, callers, keepFilteredOut);
        foreach (var narrowing in narrowings)
        {
            await Timings.TimeAsync(narrowing, async () => { await narrowing.PrepareAsync(prepared, this, ct); return 0; });
        }
        var stepped = new List<Step>();
        foreach (var caller in callers.Where(c => !without.Has(c.FoundBy)))
        {
            var step = new StepCandidate(prepared, caller);
            foreach (var narrowing in narrowings.Where(n => n.ShouldRun(step)))
            {
                Timings.Time(narrowing, () =>
                {
                    var before = step.Nodes.Count;
                    narrowing.Run(step);
                    return before > 0 && step.Nodes.Count == 0 ? 1 : 0;
                });
            }
            stepped.AddRange(step.Nodes.Select(node => new Step(node, caller.FoundBy, step.FilteredOutBy)));
        }
        foreach (var narrowing in narrowings)
        {
            var before = stepped.Count;
            stepped = await Timings.TimeAsync(narrowing, () => narrowing.FilterAsync(prepared, stepped, this, ct), kept => before - kept.Count);
        }
        return stepped;
    }

    /// <summary>
    /// For each member the walk reached, the rules every path to it from <paramref name="first"/> takes, and those any
    /// path takes: a fixpoint over the steps, since calls can be recursive. A member reached as several nodes (as
    /// different types) needs what all of them need.
    /// </summary>
    static (Dictionary<ISymbol, Rules> Needs, Dictionary<ISymbol, Rules> Uses) RulesOf(WalkNode first, IEnumerable<WalkNode> nodes, Dictionary<WalkNode, List<(WalkNode From, Step Step)>> steps)
    {
        var order = nodes.ToList();
        var needs = order.ToDictionary(n => n, n => n == first ? default : Rules.All, WalkNode.Comparer);
        var uses = order.ToDictionary(n => n, _ => default(Rules), WalkNode.Comparer);
        for (var changed = true; changed;)
        {
            changed = false;
            foreach (var node in order.Where(n => steps.ContainsKey(n)))
            {
                var need = node == first ? default : Rules.All;
                var use = default(Rules);
                foreach (var (from, step) in steps[node])
                {
                    var rules = step.FilteredOutBy is { } filter ? new Rules().With(step.FoundBy).With(filter) : new Rules().With(step.FoundBy);
                    need = need.And(needs[from].Or(rules));
                    use = use.Or(uses[from].Or(rules));
                }
                changed |= need != needs[node] || use != uses[node];
                (needs[node], uses[node]) = (need, use);
            }
        }
        return (Combined(needs, (a, b) => a.And(b)), Combined(uses, (a, b) => a.Or(b)));

        static Dictionary<ISymbol, Rules> Combined(Dictionary<WalkNode, Rules> rules, Func<Rules, Rules, Rules> combine) =>
            rules.GroupBy(r => r.Key.Symbol, SymbolIdentity.Instance).ToDictionary(g => g.Key, g => g.Select(r => r.Value).Aggregate(combine), SymbolIdentity.Instance);
    }

    /// <summary>A call site's argument for one parameter (see <see cref="References.ArgumentAtAsync"/>).</summary>
    public sealed record Argument(ISymbol Caller, ITypeSymbol? Type, IParameterSymbol? PassedOn);

    /// <summary>
    /// The types an object declared as <paramref name="type"/> can have at run time, when the solution holds them all:
    /// subclasses of a class declared in the solution, and implementations of such an interface, are in the solution
    /// too. So a call on an <c>IAmazonSimpleEmailService</c> can't reach <c>ApplicationCacheHostedService.Dispose</c>,
    /// though an open world would allow a subclass implementing both. Null for a type declared outside the solution.
    /// </summary>
    public Task<IReadOnlyList<INamedTypeSymbol>?> RuntimeTypesAsync(INamedTypeSymbol? type, CancellationToken ct) =>
        type is null || !type.Locations.Any(l => l.IsInSource) ? Task.FromResult<IReadOnlyList<INamedTypeSymbol>?>(null)
        : _runtimeTypes.GetOrAdd(type.OriginalDefinition, t => new(async () =>
        {
            var original = (INamedTypeSymbol)t;
            var subtypes = original.TypeKind == TypeKind.Interface
                ? await SymbolFinder.FindImplementationsAsync(original, solution, transitive: true, cancellationToken: ct)
                : await SymbolFinder.FindDerivedClassesAsync(original, solution, transitive: true, cancellationToken: ct);
            return [original, .. subtypes];
        })).Value;

    /// <summary>
    /// The constructions of generic <paramref name="definition"/> that its subclasses in the solution derive from:
    /// <c>Repository&lt;User, Guid&gt;</c> for <c>UserRepository</c>.
    /// </summary>
    public async Task<IReadOnlyList<INamedTypeSymbol>> SubclassedAsync(INamedTypeSymbol definition, CancellationToken ct) =>
        [.. (await RuntimeTypesAsync(definition, ct) ?? [])
            .Select(t => Symbols.SelfAndBases(t).FirstOrDefault(b => !b.IsDefinition && SymbolIdentity.Instance.Equals(b.OriginalDefinition, definition)))
            .OfType<INamedTypeSymbol>()
            .Distinct<INamedTypeSymbol>(SymbolIdentity.Instance)];

    Task<IReadOnlyList<Caller>> CallersAsync(ISymbol symbol, CancellationToken ct) =>
        _callers.GetOrAdd(symbol, s => new(() => FindCallersAsync(s, ct))).Value;

    /// <summary>
    /// What every step methodology that should run finds, tier by tier: each tier sees what the ones before it found.
    /// The callers are sorted, so the reported call chains are deterministic.
    /// </summary>
    async Task<IReadOnlyList<Caller>> FindCallersAsync(ISymbol symbol, CancellationToken ct)
    {
        var results = new MethodologyResult?[Methodologies.All.Count];
        foreach (var tier in Methodologies.StepTiers)
        {
            await Task.WhenAll(tier.Select(async step =>
            {
                var context = new StepContext(this, symbol, results, step);
                if (step.ShouldRun(context))
                {
                    results[step.Index] = await Timings.TimeAsync(step, () => step.RunAsync(context, ct), r => r.Results.Count);
                }
            }));
        }
        return
        [
            .. results.OfType<MethodologyResult>().SelectMany(r => r.Results).OfType<Caller>()
                .DistinctBy(c => (SymbolIdentity.Key(c.Symbol), c.FoundBy, c.Receiver?.ToDisplayString(), c.OnThis, c.Parameter?.Ordinal))
                .OrderBy(c => c.Symbol.ToDisplayString(), StringComparer.Ordinal)
                .ThenBy(c => c.FoundBy.Index)
                .ThenBy(c => c.OnThis)
                .ThenBy(c => c.Receiver?.ToDisplayString(), StringComparer.Ordinal)
                .ThenBy(c => c.Parameter?.Ordinal ?? -1),
        ];
    }

    /// <summary>
    /// The members whose code runs <paramref name="symbol"/> at each of its <see cref="References.SitesAsync"/>, and what
    /// each call is made on: the first site methodology that takes a site decides it.
    /// </summary>
    public async Task<List<Caller>> CallersAtSitesAsync(ISymbol symbol, bool anyMention, CancellationToken ct)
    {
        var callers = new List<Caller>();
        foreach (var (document, position) in await References.SitesAsync(symbol, [.. Symbols.Contracts(symbol)], anyMention, ct))
        {
            var model = (await document.GetSemanticModelAsync(ct))!;
            var receiver = symbol.IsStatic || symbol is INamedTypeSymbol ? default : await References.ReceiverAtAsync(model, position, ct);
            var site = new SiteContext(this, symbol, document, model, position, anyMention, receiver, ct);
            foreach (var methodology in Methodologies.Sites.Where(m => m.ShouldRun(site)))
            {
                if (await Timings.TimeAsync(methodology, () => methodology.RunAsync(site, ct), m => m?.Count ?? 0) is { } members)
                {
                    callers.AddRange(members.Where(c => !SymbolIdentity.Instance.Equals(c, symbol.OriginalDefinition))
                        .Select(c => new Caller(methodology, InContextOf(c, symbol.ContainingType), receiver.Receiver, receiver.OnThis, receiver.Parameter)));
                    break;
                }
            }
        }
        return callers;
    }

    /// <summary>
    /// The entry points of the executables that render the views naming <paramref name="name"/>: a member only a view
    /// uses runs wherever its host renders views, since which action renders a view isn't traced.
    /// </summary>
    public async Task<IEnumerable<ISymbol>> ViewHostsAsync(string name, CancellationToken ct)
    {
        var entries = new List<ISymbol>();
        foreach (var project in References.ViewsNaming(name).Select(Hosts.ProjectOf).OfType<Project>().DistinctBy(p => p.Id))
        {
            entries.AddRange(await Hosts.EntriesAsync(project, ct));
        }
        return entries.Distinct(SymbolIdentity.Instance);
    }

    /// <summary>An action or entry point: where a walk finds what reaches a change.</summary>
    public static bool IsRoot(ISymbol symbol) => Controllers.IsAction(symbol) || MinimalApi.IsHandler(symbol) || EntryPoint.Kind(symbol) is not null;

    /// <summary>Why nothing calls <paramref name="symbol"/>, and whether that makes it dead code rather than a gap.</summary>
    DeadEnd DeadEndOf(ISymbol symbol) => symbol switch
    {
        INamedTypeSymbol type when FrameworkCalls.IsEfMigration(type) => new(symbol, "EF migration", Ignored: true),
        INamedTypeSymbol type when !Discoverable(type) => new(symbol, "nothing names its type, and reflection has nothing to find it by", Ignored: true),
        INamedTypeSymbol => new(symbol, "nothing in code names its type (created by reflection?)", Ignored: false),
        IMethodSymbol { MethodKind: MethodKind.Constructor } when Symbols.IsAttribute(symbol.ContainingType) => new(symbol, "nothing applies the attribute", Ignored: true),
        IMethodSymbol when AutoMapperMaps.IsProfileConstructor(symbol) => new(symbol, "nothing maps the AutoMapper profile's types", Ignored: true),
        IMethodSymbol { MethodKind: MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation } => References.ViewsNaming(symbol.Name).Any()
            ? new(symbol, "named in a Razor view", Ignored: false)
            : new(symbol, "nothing calls it", Ignored: true),
        IFieldSymbol { IsStatic: true } or IPropertySymbol { IsStatic: true } => new(symbol, "nothing reads it", Ignored: true),
        IMethodSymbol { MethodKind: MethodKind.Constructor } => new(symbol, "no callers in code (constructed by reflection?)", Ignored: false),
        _ => new(symbol, "no callers in code", Ignored: false),
    };

    /// <summary>
    /// Whether reflection could find a type that nothing names, to create it: it carries an attribute, or it derives
    /// from a framework type the framework calls (a controller, a hub, an AutoMapper profile). Scanning for a type of
    /// the solution's is traced: see <see cref="Tracing.Steps.ScanningStep"/>.
    /// </summary>
    public static bool Discoverable(INamedTypeSymbol type) =>
        !Symbols.IsException(type) // only new makes one
        && (type.GetAttributes().Any(a => !FrameworkCalls.IsAnnotation(a)) || Symbols.SelfAndBases(type).Skip(1).Concat(type.AllInterfaces).Any(FrameworkCalls.IsCalledType));

    /// <summary>
    /// The members an attribute (or one derived from it) is applied to. On a parameter, that's its method; on a
    /// controller, every action it and its subclasses declare. Other types are left out: what uses them isn't a call.
    /// Code that creates one with <c>new</c> counts too: it hands the instance to the framework (a global filter).
    /// </summary>
    public Task<IReadOnlyList<ISymbol>> DecoratedAsync(INamedTypeSymbol attribute, CancellationToken ct) =>
        _decorated.GetOrAdd(attribute, a => new(() => FindDecoratedAsync((INamedTypeSymbol)a, ct))).Value;

    async Task<IReadOnlyList<ISymbol>> FindDecoratedAsync(INamedTypeSymbol attribute, CancellationToken ct)
    {
        var decorated = new List<ISymbol>();
        foreach (var constructor in (await Symbols.SelfAndDerivedAsync(attribute, solution, ct)).SelectMany(t => t.InstanceConstructors))
        {
            foreach (var (document, position) in await References.SitesAsync(constructor, [], anyMention: false, ct))
            {
                var usage = (await document.GetSyntaxRootAsync(ct))!.FindToken(position).Parent?.FirstAncestorOrSelf<AttributeSyntax>();
                var model = (await document.GetSemanticModelAsync(ct))!;
                if (usage?.Parent?.Parent is not { } target)
                {
                    // `new XAttribute()`: an instance handed to MVC (`config.Filters.Add`, a model convention) runs for
                    // what the code that creates it sets up. Skipping it made Api's global exception filter dead code (#8684).
                    decorated.AddRange(await References.CallersAtAsync(model, position, ct));
                    continue;
                }
                switch (model.GetDeclaredSymbol(target, ct))
                {
                    case INamedTypeSymbol type when Controllers.IsControllerLike(type):
                        decorated.AddRange(await Controllers.DeclaredActionsAsync(type, solution, ct));
                        break;
                    case IParameterSymbol parameter when Symbols.Member(parameter.ContainingSymbol) is { } method:
                        decorated.Add(method);
                        break;
                    case { } member when member is not INamedTypeSymbol && Symbols.Member(member) is { } owner:
                        decorated.Add(owner);
                        break;
                }
            }
        }
        return [.. decorated.Distinct(SymbolIdentity.Instance)];
    }

    /// <summary>
    /// <paramref name="caller"/> constructed with <paramref name="context"/>'s type arguments, when it's a member of one of
    /// <paramref name="context"/>'s generic base types. <c>Repository&lt;T&gt;.UpsertAsync</c> calling into
    /// <c>WidgetRepository.ReplaceAsync</c> is <c>Repository&lt;Widget&gt;.UpsertAsync</c>, and its own callers are then
    /// only calls on widgets, not on every repository.
    /// </summary>
    static ISymbol InContextOf(ISymbol caller, INamedTypeSymbol? context)
    {
        if (caller.ContainingType is not { IsGenericType: true } generic)
        {
            return caller;
        }
        for (var type = context; type is not null; type = type.BaseType)
        {
            if (!type.IsDefinition && SymbolIdentity.Instance.Equals(type.OriginalDefinition, generic.OriginalDefinition))
            {
                return type.GetMembers(caller.Name).FirstOrDefault(m => SymbolIdentity.Instance.Equals(m.OriginalDefinition, caller)) ?? caller;
            }
        }
        return caller;
    }

    /// <summary>What every call site of <paramref name="callee"/> passes for its parameter at <paramref name="ordinal"/>.</summary>
    public Task<IReadOnlyList<Argument>> ArgumentsAsync(ISymbol callee, int ordinal, CancellationToken ct) =>
        _arguments.GetOrAdd((callee, ordinal), key => new(() => FindArgumentsAsync(key.Item1, key.Item2, ct))).Value;

    async Task<IReadOnlyList<Argument>> FindArgumentsAsync(ISymbol callee, int ordinal, CancellationToken ct)
    {
        var arguments = new List<Argument>();
        foreach (var (document, position) in await References.SitesAsync(callee, [.. Symbols.Contracts(callee)], anyMention: false, ct))
        {
            var model = (await document.GetSemanticModelAsync(ct))!;
            var (type, passedOn) = await References.ArgumentAtAsync(model, position, ordinal, ct);
            arguments.AddRange((await References.CallersAtAsync(model, position, ct)).Select(caller => new Argument(caller, type, passedOn)));
        }
        return arguments;
    }

    sealed class ParameterKeyComparer : IEqualityComparer<(ISymbol Symbol, int Ordinal)>
    {
        public bool Equals((ISymbol Symbol, int Ordinal) x, (ISymbol Symbol, int Ordinal) y) => x.Ordinal == y.Ordinal && SymbolIdentity.Instance.Equals(x.Symbol, y.Symbol);

        public int GetHashCode((ISymbol Symbol, int Ordinal) key) => HashCode.Combine(SymbolIdentity.Instance.GetHashCode(key.Symbol), key.Ordinal);
    }

    static List<ISymbol> PathFrom(WalkNode root, Dictionary<WalkNode, WalkNode?> parents)
    {
        var chain = new List<ISymbol>();
        for (var node = root; node is not null; node = parents[node])
        {
            chain.Add(node.Symbol);
        }
        return chain;
    }
}
