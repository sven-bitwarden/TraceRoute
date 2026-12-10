using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using TraceRoute.Endpoints;

namespace TraceRoute.Analysis;

/// <param name="Chain">The call path from the root, the action or entry point the walk reached (first), down to the changed member (last).</param>
/// <param name="Needs">The rules every path from the changed member to the root takes: without one of them, the walk wouldn't find it.</param>
/// <param name="Uses">The rules any path takes.</param>
public sealed record Hit(IReadOnlyList<ISymbol> Chain, Rules Needs, Rules Uses)
{
    public ISymbol Root => Chain[0];
}

/// <param name="Actions">Controller actions that reach the member.</param>
/// <param name="EntryPoints">Other entry points that reach it (see <see cref="EntryPoint"/>).</param>
/// <param name="DeadEnds">Callers nothing calls that aren't actions or entry points: where the walk ran out.</param>
/// <param name="DepthLimited">The walk stopped somewhere because it hit the maximum depth, not because it ran out of callers.</param>
public sealed record Reach(IReadOnlyList<Hit> Actions, IReadOnlyList<Hit> EntryPoints, IReadOnlyList<DeadEnd> DeadEnds, bool DepthLimited);

/// <param name="Reason">Why nothing reaches it, e.g. "nothing calls it" or "named in a Razor view".</param>
/// <param name="Ignored">It provably can't run in production (dead code), so it's no gap in the trace.</param>
public sealed record DeadEnd(ISymbol Symbol, string Reason, bool Ignored);

/// <summary>
/// Walks references backwards from a member to the controller actions and other entry points that can reach it. A
/// call through an interface or a base class counts when it can dispatch to the member, so DI-resolved services are
/// followed, but a call to the same contract on an unrelated type (another repository, <c>object.ToString</c>) isn't.
/// Code that runs without a call by name is followed too (see <see cref="ImplicitCallersAsync"/>).
/// </summary>
/// <param name="newProperties">The properties (<c>Type.Name</c>) only this side of the change declares.</param>
/// <param name="without">Rules switched off, to measure what they find or remove (<c>--without</c>).</param>
public sealed class CallerGraph(Solution solution, IReadOnlySet<string>? newProperties = null, Rules without = default)
{
    readonly ConcurrentDictionary<ISymbol, Lazy<Task<IReadOnlyList<Caller>>>> _callers = new(SymbolIdentity.Instance);
    readonly ConcurrentDictionary<ISymbol, Lazy<Task<IReadOnlyList<ISymbol>>>> _decorated = new(SymbolIdentity.Instance);
    readonly ConcurrentDictionary<ISymbol, Lazy<Task<IReadOnlyList<INamedTypeSymbol>?>>> _runtimeTypes = new(SymbolIdentity.Instance);
    readonly ConcurrentDictionary<(ISymbol, int), Lazy<Task<IReadOnlyList<Argument>>>> _arguments = new(new ParameterKeyComparer());

    public Solution Solution => solution;

    public References References { get; } = new(solution, newProperties ?? new HashSet<string>());

    public Hosts Hosts { get; } = new(solution);

    Serializers Serializers => field ??= new(References);

    /// <summary>
    /// A breadth-first walk up the callers. Each level's callers are searched concurrently, then claimed in order, so
    /// the result is deterministic. Each step remembers which type the code runs as (see <see cref="Node"/>), and every
    /// step is kept with the rule that made it, so each hit knows which rules its paths need and use.
    /// </summary>
    public async Task<Reach> FindReachAsync(ISymbol start, int maxDepth, CancellationToken ct)
    {
        var first = new Node(start, start is { IsStatic: false, ContainingType: { } owner } and not INamedTypeSymbol ? owner : null);
        var parents = new Dictionary<Node, Node?>(Node.Comparer) { [first] = null };
        var steps = new Dictionary<Node, List<(Node From, Rule Rule)>>(Node.Comparer);
        var reported = new HashSet<ISymbol>(SymbolIdentity.Instance);
        List<(Node Node, bool Action)> roots = [];
        List<DeadEnd> deadEnds = [];
        var depthLimited = false;

        List<Node> level = [first];
        for (var depth = 0; level.Count > 0; depth++)
        {
            foreach (var node in level.Where(n => reported.Add(n.Symbol)))
            {
                // Actions and entry points are recorded, but the walk goes on past them: code can call them too (deprecated
                // aliases, wrappers, a job run from an admin action). An entry point reached through another one is the same entry.
                if (Controllers.IsAction(node.Symbol))
                {
                    roots.Add((node, true));
                }
                else if (EntryPoint.Kind(node.Symbol) is not null && !PathFrom(node, parents).Skip(1).Any(s => EntryPoint.Kind(s) is not null))
                {
                    roots.Add((node, false));
                }
            }
            if (depth >= maxDepth)
            {
                depthLimited = true;
                break;
            }

            var callers = await Task.WhenAll(level.Select(node => CallersAsync(node.Symbol, ct)));
            var runtimeTypes = await Task.WhenAll(level.Select(node => RuntimeTypesAsync(node.As, ct)));
            var next = new List<Node>();
            foreach (var ((node, found), runtime) in level.Zip(callers).Zip(runtimeTypes))
            {
                if (found.Count == 0 && !IsRoot(node.Symbol))
                {
                    deadEnds.Add(DeadEndOf(node.Symbol));
                }
                var stepped = found.Where(caller => !without.Has(caller.Rule))
                    .SelectMany(caller => node.Step(caller, runtime, without).Select(n => (Node: n, caller.Rule))).ToList();
                if (node.Passed is { } passed)
                {
                    stepped = await PassingAsync(node.Symbol, passed, stepped, ct);
                }
                foreach (var (caller, rule) in stepped)
                {
                    (CollectionsMarshal.GetValueRefOrAddDefault(steps, caller, out _) ??= []).Add((node, rule));
                    if (parents.TryAdd(caller, node))
                    {
                        next.Add(caller);
                    }
                }
            }
            level = next;
        }

        var (needs, uses) = RulesOf(first, parents.Keys, steps);
        var hits = roots.Select(root => (root.Action, Hit: new Hit(PathFrom(root.Node, parents), needs[root.Node.Symbol], uses[root.Node.Symbol]))).ToList();
        return new Reach([.. hits.Where(h => h.Action).Select(h => h.Hit)], [.. hits.Where(h => !h.Action).Select(h => h.Hit)], deadEnds, depthLimited);
    }

    /// <summary>
    /// For each member the walk reached, the rules every path to it from <paramref name="first"/> takes, and those any
    /// path takes: a fixpoint over the steps, since calls can be recursive. A member reached as several nodes (as
    /// different types) needs what all of them need.
    /// </summary>
    static (Dictionary<ISymbol, Rules> Needs, Dictionary<ISymbol, Rules> Uses) RulesOf(Node first, IEnumerable<Node> nodes, Dictionary<Node, List<(Node From, Rule Rule)>> steps)
    {
        var order = nodes.ToList();
        var needs = order.ToDictionary(n => n, n => n == first ? default : Rules.All, Node.Comparer);
        var uses = order.ToDictionary(n => n, _ => default(Rules), Node.Comparer);
        for (var changed = true; changed;)
        {
            changed = false;
            foreach (var node in order.Where(n => steps.ContainsKey(n)))
            {
                var need = node == first ? default : Rules.All;
                var use = default(Rules);
                foreach (var (from, rule) in steps[node])
                {
                    need = need.And(needs[from].With(rule));
                    use = use.Or(uses[from].With(rule));
                }
                changed |= need != needs[node] || use != uses[node];
                (needs[node], uses[node]) = (need, use);
            }
        }
        return (Combined(needs, (a, b) => a.And(b)), Combined(uses, (a, b) => a.Or(b)));

        static Dictionary<ISymbol, Rules> Combined(Dictionary<Node, Rules> rules, Func<Rules, Rules, Rules> combine) =>
            rules.GroupBy(r => r.Key.Symbol, SymbolIdentity.Instance).ToDictionary(g => g.Key, g => g.Select(r => r.Value).Aggregate(combine), SymbolIdentity.Instance);
    }

    /// <summary>A call site's member, and what the call is made on.</summary>
    /// <param name="Receiver">The static type of the object the member is called on; null when it's unknown, static or <c>this</c>.</param>
    /// <param name="OnThis">Called on <c>this</c> (or <c>base</c>), so the caller runs on the same object.</param>
    /// <param name="Parameter">Called on one of the caller's own parameters, so the caller's callers decide what it is.</param>
    /// <param name="Rule">The rule that found the caller.</param>
    sealed record Caller(ISymbol Symbol, Rule Rule, ITypeSymbol? Receiver = null, bool OnThis = false, IParameterSymbol? Parameter = null);

    /// <summary>The walked object reaches a method as the argument for its parameter at <paramref name="Ordinal"/>, and is a <paramref name="Type"/>.</summary>
    sealed record Passing(int Ordinal, INamedTypeSymbol Type);

    /// <summary>A call site's argument for one parameter (see <see cref="References.ArgumentAtAsync"/>).</summary>
    sealed record Argument(ISymbol Caller, ITypeSymbol? Type, IParameterSymbol? PassedOn);

    /// <summary>
    /// A member in the walk, and the type of the object it runs as, when that's narrower than its declaring type. When
    /// <c>Tokenable.Valid</c> calls the abstract <c>this.TokenIsValid()</c>, the walk from one override reaches
    /// <c>Valid</c> as that override's type, and only calls to <c>Valid</c> on an object that can be that type count.
    /// <paramref name="Passed"/> is set when the member gets that object as an argument instead (see <see cref="PassingAsync"/>).
    /// </summary>
    sealed record Node(ISymbol Symbol, INamedTypeSymbol? As, Passing? Passed = null)
    {
        public static readonly IEqualityComparer<Node> Comparer = new NodeComparer();

        /// <param name="runtimeTypes">Every type an <see cref="As"/> object can have, when the solution knows them all.</param>
        /// <returns>
        /// The caller as a node; none when its call can't be on an object of this node's type. A call on a value of the
        /// caller's own type parameter (<c>data.ToToken()</c> in <c>DataProtectorTokenFactory&lt;T&gt;.Protect</c>) is the
        /// caller as constructed for this node's type and its bases that <c>T</c> allows, so its own callers are only
        /// those for that type (#7743: not every token's <c>Protect</c>).
        /// </returns>
        /// <param name="without">Narrowings switched off.</param>
        public IEnumerable<Node> Step(Caller caller, IReadOnlyList<INamedTypeSymbol>? runtimeTypes, Rules without)
        {
            if (without.Has(Rule.ClosedWorld))
            {
                runtimeTypes = null;
            }
            if (As is null)
            {
                return [new Node(caller.Symbol, caller.OnThis && !without.Has(Rule.ThisNarrowing) ? caller.Symbol.ContainingType : null)];
            }
            if (caller.OnThis)
            {
                return without.Has(Rule.ThisNarrowing) ? [new Node(caller.Symbol, null)]
                    : caller.Symbol.ContainingType is { } type && CanBe(type) ? [new Node(caller.Symbol, Symbols.IsBase(type, As) ? As : type)]
                    : [];
            }
            if (!without.Has(Rule.TypeParameterNarrowing)
                && caller.Receiver is ITypeParameterSymbol { TypeParameterKind: TypeParameterKind.Type } parameter
                && caller.Symbol.ContainingType is { IsGenericType: true } generic
                && SymbolIdentity.Instance.Equals(parameter.ContainingSymbol, generic.OriginalDefinition))
            {
                return Symbols.SelfAndBases(As).Where(t => parameter.ConstraintTypes.All(c => c is not INamedTypeSymbol constraint || Symbols.IsBase(constraint, t)))
                    .Select(t => generic.OriginalDefinition.Construct([.. generic.OriginalDefinition.TypeParameters.Select(p => SymbolIdentity.Instance.Equals(p, parameter) ? t : (ITypeSymbol)p)]))
                    .Select(constructed => constructed.GetMembers(caller.Symbol.Name).FirstOrDefault(m => SymbolIdentity.Instance.Equals(m.OriginalDefinition, caller.Symbol.OriginalDefinition)))
                    .OfType<ISymbol>()
                    .Select(member => new Node(member, null));
            }
            return caller.Receiver is null || without.Has(Rule.ReceiverNarrowing) || CanBe(caller.Receiver) ? [new Node(caller.Symbol, null, PassedAs(caller.Parameter))] : [];

            // query.Run() on GetCountFromQuery's own parameter: what its callers pass decides whether it runs this Run.
            Passing? PassedAs(IParameterSymbol? parameter) =>
                !without.Has(Rule.ParameterNarrowing) && parameter is { ContainingSymbol: IMethodSymbol method }
                && SymbolIdentity.Instance.Equals(method.OriginalDefinition, caller.Symbol.OriginalDefinition)
                    ? new Passing(parameter.Ordinal, As)
                    : null;

            bool CanBe(ITypeSymbol type) => runtimeTypes is null
                ? Symbols.CanBeBoth(type, As)
                : type is not INamedTypeSymbol { TypeKind: not TypeKind.Error } named || runtimeTypes.Any(t => Symbols.IsBase(named, t));
        }

        sealed class NodeComparer : IEqualityComparer<Node>
        {
            public bool Equals(Node? x, Node? y) =>
                x is not null && y is not null && SymbolIdentity.Instance.Equals(x.Symbol, y.Symbol) && SymbolIdentity.Instance.Equals(x.As, y.As)
                && x.Passed?.Ordinal == y.Passed?.Ordinal && SymbolIdentity.Instance.Equals(x.Passed?.Type, y.Passed?.Type);

            public int GetHashCode(Node node) => SymbolIdentity.Instance.GetHashCode(node.Symbol);
        }
    }

    /// <summary>
    /// The types an object declared as <paramref name="type"/> can have at run time, when the solution holds them all:
    /// subclasses of a class declared in the solution, and implementations of such an interface, are in the solution
    /// too. So a call on an <c>IAmazonSimpleEmailService</c> can't reach <c>ApplicationCacheHostedService.Dispose</c>,
    /// though an open world would allow a subclass implementing both. Null for a type declared outside the solution.
    /// </summary>
    Task<IReadOnlyList<INamedTypeSymbol>?> RuntimeTypesAsync(INamedTypeSymbol? type, CancellationToken ct) =>
        type is null || !type.Locations.Any(l => l.IsInSource) ? Task.FromResult<IReadOnlyList<INamedTypeSymbol>?>(null)
        : _runtimeTypes.GetOrAdd(type.OriginalDefinition, t => new(async () =>
        {
            var original = (INamedTypeSymbol)t;
            var subtypes = original.TypeKind == TypeKind.Interface
                ? await SymbolFinder.FindImplementationsAsync(original, solution, transitive: true, cancellationToken: ct)
                : await SymbolFinder.FindDerivedClassesAsync(original, solution, transitive: true, cancellationToken: ct);
            return [original, .. subtypes];
        })).Value;

    Task<IReadOnlyList<Caller>> CallersAsync(ISymbol symbol, CancellationToken ct) =>
        _callers.GetOrAdd(symbol, s => new(() => FindCallersAsync(s, ct))).Value;

    async Task<IReadOnlyList<Caller>> FindCallersAsync(ISymbol symbol, CancellationToken ct)
    {
        var contracts = Symbols.Contracts(symbol).ToList();
        var callers = await CallersAtSitesAsync(symbol, contracts, anyMention: false, ct);
        callers.AddRange(await ImplicitCallersAsync(symbol, callers.Count > 0, ct));
        if (callers.Count == 0 && symbol is INamedTypeSymbol type)
        {
            // No origin the rules know, and no framework base to run it: something the rules don't know creates it
            // where code names it (ReadFromJsonAsync<T>(), a delegate type), or, when nothing does, where code scans for it.
            callers = await CallersAtSitesAsync(symbol, contracts, anyMention: true, ct);
            if (callers.Count == 0)
            {
                callers = await ScannersAsync(type, ct);
            }
        }
        if (callers.Count == 0 && symbol is IMethodSymbol { MethodKind: MethodKind.Ordinary } or IFieldSymbol { IsStatic: true } or IPropertySymbol { IsStatic: true })
        {
            callers.AddRange((await ViewHostsAsync(symbol.Name, ct)).Select(entry => new Caller(entry, Rule.RazorView)));
        }

        // Stable order keeps the reported call chains deterministic.
        return
        [
            .. callers.DistinctBy(c => (SymbolIdentity.Key(c.Symbol), c.Rule, c.Receiver?.ToDisplayString(), c.OnThis, c.Parameter?.Ordinal))
                .OrderBy(c => c.Symbol.ToDisplayString(), StringComparer.Ordinal)
                .ThenBy(c => c.Rule)
                .ThenBy(c => c.OnThis)
                .ThenBy(c => c.Receiver?.ToDisplayString(), StringComparer.Ordinal)
                .ThenBy(c => c.Parameter?.Ordinal ?? -1),
        ];
    }

    /// <summary>
    /// The members at <see cref="References.SitesAsync"/>, with what each call is made on. A call is a
    /// <see cref="Rule.Dispatch"/> when it's made on a type the member's own type derives from (an interface, a base, or
    /// <c>this</c> in a base type).
    /// </summary>
    async Task<List<Caller>> CallersAtSitesAsync(ISymbol symbol, IReadOnlyList<ISymbol> contracts, bool anyMention, CancellationToken ct)
    {
        var callers = new List<Caller>();
        foreach (var (document, position) in await References.SitesAsync(symbol, contracts, anyMention, ct))
        {
            var model = (await document.GetSemanticModelAsync(ct))!;
            var (receiver, onThis, parameter) = symbol.IsStatic || symbol is INamedTypeSymbol ? (null, false, null) : await References.ReceiverAtAsync(model, position, ct);
            var (members, found) = await References.CallersAtAsync(model, position, symbol is INamedTypeSymbol, ct);
            foreach (var caller in members.Where(c => !SymbolIdentity.Instance.Equals(c, symbol.OriginalDefinition)))
            {
                var rule = found ?? (symbol is INamedTypeSymbol ? anyMention ? Rule.AnyMention : Rule.Origin
                    : (onThis ? caller.ContainingType : receiver) is INamedTypeSymbol on && symbol.ContainingType is { } own && !Symbols.IsBase(own, on) ? Rule.Dispatch
                    : Rule.Call);
                callers.Add(new Caller(InContextOf(caller, symbol.ContainingType), rule, receiver, onThis, parameter));
            }
        }
        return callers;
    }

    /// <summary>
    /// Code that runs without being called by name:
    /// <list type="bullet">
    /// <item>A constructor runs for every use of the object, so the type's members are its callers. DI constructs most
    /// services, and a constructor that breaks breaks every resolution. A static constructor runs before any member.</item>
    /// <item>A member the framework calls (an override or implementation of a framework member, one with an attribute)
    /// runs wherever the framework gets its type: the type's usages are its callers.</item>
    /// <item>A property or field that no code uses is read by reflection (model binding, serialization, configuration),
    /// so its type's usages are its callers too. A public property code does use is still read by the code that
    /// serializes its type (see <see cref="Serializers"/>).</item>
    /// <item>ASP.NET reads an attribute (its members, filters, binding metadata) for whatever it decorates.</item>
    /// <item>MVC creates a controller for each request to one of its actions, so those are the controller type's callers
    /// (an <c>OnActionExecuting</c> override, a field nothing reads).</item>
    /// <item>A type nothing names (registered by scanning) with a framework generic base runs for the base's first type
    /// argument, what the framework dispatches on: <c>AuthorizationHandler&lt;TRequirement, TResource&gt;</c> wherever
    /// the requirement is used, a validator or converter wherever its model is. The others only come along.</item>
    /// </list>
    /// </summary>
    async Task<IEnumerable<Caller>> ImplicitCallersAsync(ISymbol symbol, bool calledInCode, CancellationToken ct)
    {
        if (symbol is INamedTypeSymbol named)
        {
            return Symbols.IsAttribute(named) ? (await DecoratedAsync(named, ct)).Select(decorated => new Caller(decorated, Rule.Attribute))
                : Controllers.IsControllerLike(named) ? (await Controllers.ActionsOnAsync(named, solution, ct)).Select(action => new Caller(action, Rule.Controller))
                : calledInCode ? []
                : FrameworkArguments(named).Select(argument => new Caller(argument, Rule.FrameworkArgument));
        }
        if (symbol.ContainingType is not { } type || IsRoot(symbol))
        {
            return [];
        }
        if (Symbols.IsAttribute(type))
        {
            return (await DecoratedAsync(type, ct)).Select(decorated => new Caller(decorated, Rule.Attribute));
        }
        // A serializer reads a public property whether or not code does; one nothing calls already reaches every origin of its type.
        IEnumerable<Caller> serialized = symbol is IPropertySymbol { IsStatic: false, DeclaredAccessibility: Accessibility.Public } property && calledInCode && !Serializers.Ignore(property)
            ? (await Serializers.OfAsync(type)).Select(site => new Caller(site.Caller, Rule.Serializer, OnThis: site.OnThis))
            : [];
        return serialized.Concat(symbol switch
        {
            IMethodSymbol { MethodKind: MethodKind.Constructor, IsStatic: false } => Symbols.InstanceMembers(type).Select(member => new Caller(member, Rule.Constructor, OnThis: true)),
            IMethodSymbol { MethodKind: MethodKind.StaticConstructor } => Symbols.DeclaredMembers(type).Where(member => !SymbolIdentity.Instance.Equals(member, symbol)).Select(member => new Caller(member, Rule.StaticConstructor)),
            _ when FrameworkCalls.Reach(symbol) => [new Caller(type, Rule.FrameworkCallback)],
            IPropertySymbol { IsStatic: false } or IFieldSymbol { IsStatic: false } or IEventSymbol { IsStatic: false } when !calledInCode => [new Caller(type, Rule.Reflection)],
            _ => [],
        });
    }

    /// <summary>
    /// The entry points of the executables that render the views naming <paramref name="name"/>: a member only a view
    /// uses runs wherever its host renders views, since which action renders a view isn't traced.
    /// </summary>
    async Task<IEnumerable<ISymbol>> ViewHostsAsync(string name, CancellationToken ct)
    {
        var entries = new List<ISymbol>();
        foreach (var project in References.ViewsNaming(name).Select(Hosts.ProjectOf).OfType<Project>().DistinctBy(p => p.Id))
        {
            entries.AddRange(await Hosts.EntriesAsync(project, ct));
        }
        return entries.Distinct(SymbolIdentity.Instance);
    }

    static IEnumerable<INamedTypeSymbol> FrameworkArguments(INamedTypeSymbol type) =>
        Symbols.SelfAndBases(type).Skip(1).Concat(type.AllInterfaces)
            .Where(b => b.IsGenericType && !b.Locations.Any(l => l.IsInSource))
            .SelectMany(b => b.TypeArguments.Take(1).OfType<INamedTypeSymbol>())
            .Where(argument => argument.Locations.Any(l => l.IsInSource) && !SymbolIdentity.Instance.Equals(argument, type))
            .Distinct(SymbolIdentity.Instance)
            .Cast<INamedTypeSymbol>();

    /// <summary>An action or entry point: where a walk finds what reaches a change.</summary>
    static bool IsRoot(ISymbol symbol) => Controllers.IsAction(symbol) || EntryPoint.Kind(symbol) is not null;

    /// <summary>Why nothing calls <paramref name="symbol"/>, and whether that makes it dead code rather than a gap.</summary>
    DeadEnd DeadEndOf(ISymbol symbol) => symbol switch
    {
        INamedTypeSymbol type when FrameworkCalls.IsEfMigration(type) => new(symbol, "EF migration", Ignored: true),
        INamedTypeSymbol type when !Discoverable(type) => new(symbol, "nothing names its type, and reflection has nothing to find it by", Ignored: true),
        INamedTypeSymbol => new(symbol, "nothing in code names its type (created by reflection?)", Ignored: false),
        IMethodSymbol { MethodKind: MethodKind.Constructor } when Symbols.IsAttribute(symbol.ContainingType) => new(symbol, "nothing applies the attribute", Ignored: true),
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
    /// the solution's is traced: see <see cref="ScannersAsync"/>.
    /// </summary>
    static bool Discoverable(INamedTypeSymbol type) =>
        type.GetAttributes().Any(a => !FrameworkCalls.IsAnnotation(a)) || Symbols.SelfAndBases(type).Skip(1).Concat(type.AllInterfaces).Any(FrameworkCalls.IsCalledType);

    /// <summary>
    /// For a type nothing names, the code that names one of its bases from the solution in <c>typeof</c> or a generic
    /// call: scanning (<c>typeof(IScene&lt;&gt;)</c>, then registering what implements it) is where its instances come from.
    /// Found as an interface of the solution's with members to call (<c>IScene</c>), it's used as one, so what calls
    /// that interface is its caller, as for a registration (see <see cref="Registrations"/>), not the scanning startup code.
    /// </summary>
    async Task<List<Caller>> ScannersAsync(INamedTypeSymbol type, CancellationToken ct)
    {
        var callers = new List<Caller>();
        foreach (var @base in Symbols.SelfAndBases(type).Skip(1).Concat(type.AllInterfaces).Where(b => b.Locations.Any(l => l.IsInSource)))
        {
            if (@base.TypeKind == TypeKind.Interface && Registrations.IsSolutions(@base) && Symbols.CalledOn(@base) is [not INamedTypeSymbol, ..] members)
            {
                callers.AddRange(members.Select(member => new Caller(member, Rule.Scanning)));
                continue;
            }
            foreach (var (document, position) in await References.NamedAsTypeAsync(@base, ct))
            {
                var model = (await document.GetSemanticModelAsync(ct))!;
                callers.AddRange((await References.CallersAtAsync(model, position, typeUsage: false, ct)).Members.Select(caller => new Caller(caller, Rule.Scanning)));
            }
        }
        return callers;
    }

    /// <summary>
    /// The members an attribute (or one derived from it) is applied to. On a parameter, that's its method; on a
    /// controller, every action it and its subclasses declare. Other types are left out: what uses them isn't a call.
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
                if (usage?.Parent?.Parent is not { } target)
                {
                    continue; // `new XAttribute()` isn't a usage
                }
                var model = (await document.GetSemanticModelAsync(ct))!;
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

    /// <summary>
    /// The callers of <paramref name="callee"/>, which gets the walked object as an argument, that can pass it one: a
    /// call whose argument can't be a <see cref="Passing.Type"/> (<c>GetCountFromQuery(new CollectionReadCountQuery(...))</c>
    /// when the walk is on a cipher query's <c>Run</c>) doesn't count. A caller that only passes on its own parameter
    /// gets the walked object as an argument in turn. Callers that don't call it by name, and unknown arguments, count.
    /// </summary>
    async Task<List<(Node Node, Rule Rule)>> PassingAsync(ISymbol callee, Passing passed, List<(Node Node, Rule Rule)> callers, CancellationToken ct)
    {
        var arguments = await _arguments.GetOrAdd((callee, passed.Ordinal), key => new(() => ArgumentsAsync(key.Item1, key.Item2, ct))).Value;
        var kept = new List<(Node, Rule)>();
        foreach (var (caller, rule) in callers)
        {
            var sites = arguments.Where(a => SymbolIdentity.Instance.Equals(a.Caller.OriginalDefinition, caller.Symbol.OriginalDefinition)).ToList();
            var possible = sites.Where(a => a.Type is null || Symbols.CanBeBoth(a.Type, passed.Type)).ToList();
            if (sites.Count > 0 && possible.Count == 0)
            {
                continue;
            }
            var passedOn = possible.Select(a => a.PassedOn).ToList();
            kept.Add((possible.Count > 0 && passedOn.All(p => p is { ContainingSymbol: IMethodSymbol method }
                    && SymbolIdentity.Instance.Equals(method.OriginalDefinition, caller.Symbol.OriginalDefinition)
                    && p.Ordinal == passedOn[0]!.Ordinal)
                ? caller with { Passed = passed with { Ordinal = passedOn[0]!.Ordinal } }
                : caller, rule));
        }
        return kept;
    }

    async Task<IReadOnlyList<Argument>> ArgumentsAsync(ISymbol callee, int ordinal, CancellationToken ct)
    {
        var arguments = new List<Argument>();
        foreach (var (document, position) in await References.SitesAsync(callee, [.. Symbols.Contracts(callee)], anyMention: false, ct))
        {
            var model = (await document.GetSemanticModelAsync(ct))!;
            var (type, passedOn) = await References.ArgumentAtAsync(model, position, ordinal, ct);
            arguments.AddRange((await References.CallersAtAsync(model, position, false, ct)).Members.Select(caller => new Argument(caller, type, passedOn)));
        }
        return arguments;
    }

    sealed class ParameterKeyComparer : IEqualityComparer<(ISymbol Symbol, int Ordinal)>
    {
        public bool Equals((ISymbol Symbol, int Ordinal) x, (ISymbol Symbol, int Ordinal) y) => x.Ordinal == y.Ordinal && SymbolIdentity.Instance.Equals(x.Symbol, y.Symbol);

        public int GetHashCode((ISymbol Symbol, int Ordinal) key) => HashCode.Combine(SymbolIdentity.Instance.GetHashCode(key.Symbol), key.Ordinal);
    }

    static List<ISymbol> PathFrom(Node root, Dictionary<Node, Node?> parents)
    {
        var chain = new List<ISymbol>();
        for (var node = root; node is not null; node = parents[node])
        {
            chain.Add(node.Symbol);
        }
        return chain;
    }
}
