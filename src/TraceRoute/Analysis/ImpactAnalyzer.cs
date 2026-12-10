using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using TraceRoute.Changes;
using TraceRoute.Endpoints;

namespace TraceRoute.Analysis;

/// <summary>
/// Diffs each changed C# file member by member and walks callers from every changed member, or from the C# that names a
/// changed SQL object, to the routes and entry points that reach it. Removed members are walked in the base solution,
/// everything else in the head solution.
/// </summary>
/// <param name="isExcluded">Takes a repo-relative path; its changes are counted, not traced.</param>
/// <param name="without">Rules of the walk switched off (see <see cref="CallerGraph"/>).</param>
public sealed class ImpactAnalyzer(Solution baseSolution, Solution headSolution, string repoRoot, Func<string, bool> isExcluded, int maxDepth, Rules without = default)
{
    /// <summary>The database projects' folders and scripts, as in the working tree.</summary>
    readonly Lazy<(List<string> Folders, List<string> Scripts)> _database = new(() => SqlObjects.DatabaseProjects(repoRoot));

    public async Task<ImpactReport> AnalyzeAsync(IReadOnlyList<FileChange> files, TextWriter progress, CancellationToken ct)
    {
        var diffs = new Dictionary<FileChange, Diff>(ReferenceEqualityComparer.Instance);
        foreach (var file in files.Where(f => ChangeSet.IsCSharp(f.Path)))
        {
            diffs[file] = await DiffAsync(file, ct);
        }
        var baseGraph = new CallerGraph(baseSolution, Properties(ChangeKind.Removed), without);
        var headGraph = new CallerGraph(headSolution, Properties(ChangeKind.Added), without);
        var traces = new List<Task<Impact>>();
        var outOfScope = 0;
        // A Migrator script that mirrors a database-project change in the same PR is traced through that change.
        var mirrored = files.Where(f => ChangeSet.IsSql(f.Path) && InDatabaseProject(f.Path))
            .SelectMany(f => SqlObjects.Defined(f.OldText).Concat(SqlObjects.Defined(f.NewText)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var changed = files.Select(f => Path.GetFullPath(Path.Combine(repoRoot, f.Path))).ToHashSet();

        foreach (var file in files)
        {
            if (ChangeSet.IsSql(file.Path))
            {
                traces.Add(Logged(TraceSqlAsync(headGraph, file, InDatabaseProject(file.Path) ? [] : mirrored, changed, ct)));
                continue;
            }
            if (!ChangeSet.IsCSharp(file.Path))
            {
                if (isExcluded(file.Path))
                {
                    outOfScope++;
                }
                else
                {
                    traces.Add(Logged(TraceFileAsync(headGraph, file.Path, ct)));
                }
                continue;
            }
            var (oldDocument, newDocument, changes, globalUsingChanged) = diffs[file];
            if (globalUsingChanged)
            {
                traces.Add(Task.FromResult(Impact.NotTraced(new MemberChange(ChangeKind.Modified, "global using", null, null), file.Path,
                    "a global using changed: any file in the project can bind differently")));
            }

            if (isExcluded(file.Path))
            {
                outOfScope += changes.Count;
                continue;
            }

            foreach (var change in changes)
            {
                var (graph, owner, node) = change.Kind == ChangeKind.Removed
                    ? (baseGraph, oldDocument, change.OldNode)
                    : (headGraph, newDocument, change.NewNode);
                if (owner is not null && node is not null)
                {
                    traces.Add(Logged(TraceAsync(graph, change, file.Path, owner, node, ct)));
                }
                // An EF migration's designer and the model snapshot are generated, so they aren't loaded; migrations are ignored (see DeadEndOf).
                else if ((file.NewText ?? file.OldText) is { } text
                         && (text.Contains("using Microsoft.EntityFrameworkCore.Migrations;", StringComparison.Ordinal) || text.Contains(" : ModelSnapshot", StringComparison.Ordinal)))
                {
                    traces.Add(Task.FromResult(Impact.IgnoredBecause(change, file.Path, "EF migration")));
                }
                else
                {
                    traces.Add(Task.FromResult(Impact.NotTraced(change, file.Path, "not traced: the file isn't in the loaded solution")));
                }
            }
        }
        // The walks share each side's caches, so tracing them together overlaps their compilation and searches.
        return new ImpactReport(await Task.WhenAll(traces), outOfScope);

        // The properties only one side declares, which an EF model maps for the code that names them (see References.MappedByAsync).
        HashSet<string> Properties(ChangeKind kind) =>
            [.. diffs.Values.SelectMany(d => d.Changes).Where(c => c.Kind == kind && (c.NewNode ?? c.OldNode) is PropertyDeclarationSyntax).Select(c => c.Display)];

        async Task<Impact> Logged(Task<Impact> trace)
        {
            var impact = await trace;
            lock (progress)
            {
                progress.WriteLine($"  traced {impact.Change.Display}");
            }
            return impact;
        }
    }

    record Diff(Document? Old, Document? New, IReadOnlyList<MemberChange> Changes, bool GlobalUsingChanged);

    async Task<Diff> DiffAsync(FileChange file, CancellationToken ct)
    {
        var oldDocument = Find(baseSolution, file.OldPath);
        var newDocument = Find(headSolution, file.NewPath);
        var (oldRoot, newRoot) = (await RootAsync(oldDocument, file.OldText, ct), await RootAsync(newDocument, file.NewText, ct));
        var (oldScope, newScope) = (MemberDiff.Scope(oldRoot), MemberDiff.Scope(newRoot));
        (SemanticModel, SemanticModel)? models = oldDocument is not null && newDocument is not null && !oldScope.SequenceEqual(newScope)
            ? ((await oldDocument.GetSemanticModelAsync(ct))!, (await newDocument.GetSemanticModelAsync(ct))!)
            : null;
        return new Diff(oldDocument, newDocument, MemberDiff.Compare(oldRoot, newRoot, models), !oldScope.Where(IsGlobal).SequenceEqual(newScope.Where(IsGlobal)));
    }

    async Task<Impact> TraceAsync(CallerGraph graph, MemberChange change, string file, Document document, SyntaxNode node, CancellationToken ct)
    {
        if (OnlyChangesDependencies(change))
        {
            return Impact.IgnoredBecause(change, file, "only stores injected dependencies: DI validation catches a broken registration");
        }
        var model = (await document.GetSemanticModelAsync(ct))!;
        var declared = model.GetDeclaredSymbol(node, ct) ?? model.GetEnclosingSymbol(node.SpanStart, ct);
        if (declared is not null && EfModel.IsConfiguration(declared) && await MappedAsync(graph, change, model, ct) is { } mapped)
        {
            return mapped.Count == 0
                ? Impact.IgnoredBecause(change, file, "changes only EF indexes, entities that are gone, or properties only one side has")
                : await ReachAsync(graph, change, file, mapped, ct, Rule.EfModel);
        }
        if (declared is IMethodSymbol && RegisteredServices(change, model) is { } services)
        {
            return services.Count == 0
                ? Impact.IgnoredBecause(change, file, "only removes registrations of services that are gone")
                : await ReachAsync(graph, change, file, [.. services.SelectMany(Symbols.CalledOn)], ct, Rule.Registration);
        }
        (IReadOnlyList<ISymbol> Members, Rule? Seed) traced = declared switch
        {
            // A controller's own declaration (its [Route], filters, base class) affects every action on it and on its subclasses.
            INamedTypeSymbol type when Controllers.IsControllerLike(type) => (await Controllers.DeclaredActionsAsync(type, graph.Solution, ct), Rule.Controller),
            // An attribute's own declaration (its base class, [AttributeUsage]) affects whatever it decorates.
            INamedTypeSymbol type when Symbols.IsAttribute(type) => (await graph.DecoratedAsync(type, ct), Rule.Attribute),
            // Only adding interfaces changes what calls through them reach, nothing else: start from their members.
            INamedTypeSymbol when AddedInterfaces(change, model) is { Count: > 0 } added => ([.. added.SelectMany(Symbols.CalledOn)], Rule.AddedInterface),
            // Any other type's (base list, attributes, primary constructor) affects whatever uses its members, or the type itself.
            INamedTypeSymbol type => (Symbols.DeclaredMembers(type) is { Count: > 0 } members ? members : [type], Rule.TypeDeclaration),
            _ => (Symbols.Member(declared) is { } member ? [member] : [], null),
        };
        var (starts, seed) = traced;
        return starts.Count == 0
            ? Impact.NotTraced(change, file, "not traced: not inside a member")
            : await ReachAsync(graph, change, file, starts, ct, seed);
    }

    /// <summary>What the statements an EF model configuration change adds or removes map; null when one maps the whole model.</summary>
    static async Task<IReadOnlyList<ISymbol>?> MappedAsync(CallerGraph graph, MemberChange change, SemanticModel model, CancellationToken ct)
    {
        if (MemberDiff.ChangedStatements(change.OldNode, change.NewNode, model) is not { } statements)
        {
            return null;
        }
        var mapped = new List<ISymbol>();
        foreach (var (statement, statementModel) in statements)
        {
            if (await graph.References.MappedByAsync(statement, statementModel, ct) is not { } symbols)
            {
                return null;
            }
            mapped.AddRange(symbols);
        }
        return [.. mapped.Distinct(SymbolIdentity.Instance)];
    }

    /// <summary>
    /// The services a method's changed statements register, when each statement it adds or removes is a DI registration
    /// of a service of the solution's: what calls those services is what the change affects, not every request to the
    /// hosts that run the method. Null otherwise. A removed registration of a type that's gone adds nothing: the code
    /// that called the service changed too.
    /// </summary>
    static List<INamedTypeSymbol>? RegisteredServices(MemberChange change, SemanticModel model)
    {
        if (MemberDiff.ChangedStatements(change.OldNode, change.NewNode, model) is not { Count: > 0 } statements)
        {
            return null;
        }
        var services = new List<INamedTypeSymbol>();
        foreach (var (statement, statementModel) in statements)
        {
            if (Registrations.ServicesIn(statement, statementModel) is not { } registered)
            {
                return null;
            }
            foreach (var service in registered)
            {
                if (service is INamedTypeSymbol named && Registrations.IsSolutions(named))
                {
                    services.Add(named);
                }
                else if (service is not { TypeKind: TypeKind.Error } || !statementModel.IsSpeculativeSemanticModel)
                {
                    return null;
                }
            }
        }
        return [.. services.Distinct(SymbolIdentity.Instance).Cast<INamedTypeSymbol>()];
    }

    /// <summary>
    /// Whether a change only adds, removes or renames the dependencies a constructor stores: an explicit constructor
    /// that only assigns its parameters (<c>?? throw</c> allowed) and passes them to <c>base</c>/<c>this</c>, a class's
    /// primary constructor parameters, or a private field holding one. What uses a new dependency changed too, and DI
    /// validation (<c>ValidateOnBuild</c>) catches a broken registration, so the change itself reaches nothing. A
    /// parameter on both sides must keep its type and where it's stored. Records are left out: their parameters are data.
    /// </summary>
    static bool OnlyChangesDependencies(MemberChange change) => (change.OldNode, change.NewNode) switch
    {
        (ConstructorDeclarationSyntax or null, ConstructorDeclarationSyntax or null) => Stores(change.OldNode) is { } old && Stores(change.NewNode) is { } @new && Agree(old, @new),
        (ClassDeclarationSyntax or StructDeclarationSyntax, ClassDeclarationSyntax or StructDeclarationSyntax) =>
            !SyntaxFactory.AreEquivalent(((TypeDeclarationSyntax)change.OldNode).ParameterList, ((TypeDeclarationSyntax)change.NewNode).ParameterList) // not just names binding elsewhere
            && WithoutParameters((TypeDeclarationSyntax)change.OldNode).IsEquivalentTo(WithoutParameters((TypeDeclarationSyntax)change.NewNode))
            && Agree(Parameters((TypeDeclarationSyntax)change.OldNode), Parameters((TypeDeclarationSyntax)change.NewNode)),
        (VariableDeclaratorSyntax, null) or (null, VariableDeclaratorSyntax) => HoldsADependency((VariableDeclaratorSyntax)(change.OldNode ?? change.NewNode)!),
        _ => false,
    };

    /// <summary>A private field without attributes that's unset or set to a primary constructor parameter: no serializer sees it.</summary>
    static bool HoldsADependency(VariableDeclaratorSyntax field) =>
        field is { Initializer: null or { Value: IdentifierNameSyntax }, Parent.Parent: FieldDeclarationSyntax { AttributeLists.Count: 0 } declaration }
        && !declaration.Modifiers.Any(m => m.IsKind(SyntaxKind.PublicKeyword) || m.IsKind(SyntaxKind.ProtectedKeyword) || m.IsKind(SyntaxKind.InternalKeyword));

    /// <summary>Each parameter's type and where the constructor stores it; null when it does anything else.</summary>
    static Dictionary<string, string>? Stores(SyntaxNode? node)
    {
        if (node is not ConstructorDeclarationSyntax constructor)
        {
            return node is null ? [] : null;
        }
        if (constructor.Modifiers.Any(SyntaxKind.StaticKeyword))
        {
            return null;
        }
        var stores = constructor.ParameterList.Parameters.ToDictionary(p => p.Identifier.ValueText, p => new List<string> { $"{p.Type}" });
        var passed = constructor.Initializer?.ArgumentList.Arguments.Select((argument, i) => ($"{constructor.Initializer.ThisOrBaseKeyword.Text}#{i}", argument.Expression)) ?? [];
        var body = constructor.ExpressionBody is { } arrow ? [arrow.Expression] : constructor.Body?.Statements.Select(s => (s as ExpressionStatementSyntax)?.Expression) ?? [];
        foreach (var expression in body)
        {
            if (expression is not AssignmentExpressionSyntax { RawKind: (int)SyntaxKind.SimpleAssignmentExpression } assignment)
            {
                return null;
            }
            passed = passed.Append((assignment.Left.ToString().Replace("this.", ""), assignment.Right));
        }
        foreach (var (target, value) in passed)
        {
            var stored = value is BinaryExpressionSyntax { RawKind: (int)SyntaxKind.CoalesceExpression, Right: ThrowExpressionSyntax } guard ? guard.Left : value;
            if (stored is not IdentifierNameSyntax name || !stores.TryGetValue(name.Identifier.ValueText, out var targets))
            {
                return null;
            }
            targets.Add(target);
        }
        return stores.ToDictionary(p => p.Key, p => string.Join(",", p.Value.Order(StringComparer.Ordinal)));
    }

    static Dictionary<string, string> Parameters(TypeDeclarationSyntax type) =>
        type.ParameterList?.Parameters.ToDictionary(p => p.Identifier.ValueText, p => $"{p.Type}") ?? [];

    static SyntaxNode WithoutParameters(TypeDeclarationSyntax type) => type.WithParameterList(null).WithMembers(default);

    /// <summary>Whether the parameters both sides have keep their type and where they're stored.</summary>
    static bool Agree(Dictionary<string, string> old, Dictionary<string, string> @new) =>
        old.Keys.Intersect(@new.Keys).All(name => old[name] == @new[name]);

    /// <summary>
    /// The interfaces a type declaration change adds to the base list, when that's all it changes; otherwise null.
    /// </summary>
    static List<INamedTypeSymbol>? AddedInterfaces(MemberChange change, SemanticModel model)
    {
        if (change is not { OldNode: TypeDeclarationSyntax old, NewNode: TypeDeclarationSyntax @new }
            || !SyntaxFactory.AreEquivalent(old.WithMembers(default).WithBaseList(null), @new.WithMembers(default).WithBaseList(null)))
        {
            return null;
        }
        var before = BaseNames(old);
        if (@new.BaseList is not { } baseList || !before.IsSubsetOf(BaseNames(@new)))
        {
            return null;
        }
        var added = baseList.Types.Where(t => !before.Contains(t.Type.ToString())).Select(t => model.GetTypeInfo(t.Type).Type).ToList();
        return added.All(t => t is INamedTypeSymbol { TypeKind: TypeKind.Interface }) ? [.. added.Cast<INamedTypeSymbol>()] : null;

        static HashSet<string> BaseNames(TypeDeclarationSyntax type) => type.BaseList?.Types.Select(t => t.Type.ToString()).ToHashSet() ?? [];
    }

    bool InDatabaseProject(string path) => _database.Value.Folders.Any(folder => path.StartsWith(folder, StringComparison.Ordinal));

    /// <summary>
    /// A changed procedure, function, view, table or type reaches the C# that names it, or names an object that uses
    /// it (a procedure reading a changed table). Scripts that define none of those (data fixes) aren't traced.
    /// </summary>
    /// <param name="mirrored">Objects a changed database-project script defines, which this script only mirrors.</param>
    /// <param name="changed">The full paths of every file the change touches.</param>
    async Task<Impact> TraceSqlAsync(CallerGraph graph, FileChange file, HashSet<string> mirrored, IReadOnlySet<string> changed, CancellationToken ct)
    {
        var change = new MemberChange(ChangeKind.Modified, Path.GetFileName(file.Path), null, null);
        var defined = SqlObjects.Defined(file.NewText).Union(SqlObjects.Defined(file.OldText), StringComparer.OrdinalIgnoreCase).ToList();
        if (defined.Count == 0)
        {
            return Impact.NotTraced(change, file.Path, "SQL that defines no procedure, function, view, table or type");
        }
        var own = defined.Where(name => !mirrored.Contains(name)).ToList();
        if (own.Count == 0)
        {
            return Impact.IgnoredBecause(change, file.Path, "mirrors a changed database-project script");
        }
        // A new column reaches every reader only when code the PR didn't touch has a property of its name to fill.
        var columns = SqlObjects.AddedColumns(file.OldText, file.NewText);
        if (columns is not null && await graph.References.NamedOutsideAsync(columns, changed))
        {
            columns = null;
        }
        var starts = await graph.References.NamedInStringsAsync(SqlObjects.Affected(own, columns, _database.Value.Scripts), ct);
        return starts.Count == 0
            ? Impact.IgnoredBecause(change, file.Path, "no C# names it or anything that uses it")
            : await ReachAsync(graph, change, file.Path, starts, ct, Rule.Sql);
    }

    /// <summary>
    /// A changed file that's neither C# nor SQL. A mail template reaches the code that names it: a string (<c>"Auth.WelcomeView"</c>)
    /// or a view model of its name. Any other file in a project (a project or lock file, settings, a view) reaches
    /// every executable that includes the project.
    /// </summary>
    async Task<Impact> TraceFileAsync(CallerGraph graph, string path, CancellationToken ct)
    {
        var change = new MemberChange(ChangeKind.Modified, Path.GetFileName(path), null, null);
        if (path.EndsWith(".hbs", StringComparison.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(path).Split('.')[0];
            List<ISymbol> users =
            [
                .. await graph.References.NamedInStringsAsync([name], ct),
                .. await SymbolFinder.FindSourceDeclarationsAsync(graph.Solution, name, ignoreCase: false, SymbolFilter.Type, ct),
            ];
            return users.Count == 0
                ? Impact.NotTraced(change, path, "no code names the mail template")
                : await ReachAsync(graph, change, path, users, ct, Rule.MailTemplate);
        }
        if (graph.Hosts.ProjectOf(Path.GetFullPath(Path.Combine(repoRoot, path))) is not { } project)
        {
            return Impact.NotTraced(change, path, "not C# or SQL, and in no project");
        }
        var entries = await graph.Hosts.EntriesAsync(project, ct);
        return entries.Count == 0
            ? Impact.IgnoredBecause(change, path, "no executable includes its project")
            : await ReachAsync(graph, change, path, entries, ct, Rule.ProjectFile);
    }

    /// <param name="seed">How the change got to <paramref name="starts"/>, when they aren't the changed member itself.</param>
    async Task<Impact> ReachAsync(CallerGraph graph, MemberChange change, string file, IReadOnlyList<ISymbol> starts, CancellationToken ct, Rule? seed = null)
    {
        var routes = new List<RouteHit>();
        var entryPoints = new List<EntryHit>();
        var deadEnds = new List<DeadEnd>();
        var depthLimited = false;
        foreach (var start in starts)
        {
            var reach = await graph.FindReachAsync(start, maxDepth, ct);
            deadEnds.AddRange(reach.DeadEnds);
            depthLimited |= reach.DepthLimited;
            foreach (var hit in reach.Actions)
            {
                var chain = hit.Chain.Select(Symbols.Display).ToList();
                var (needs, uses) = Seeded(hit);
                var action = (IMethodSymbol)hit.Root.OriginalDefinition;
                foreach (var controller in await Controllers.ExposingControllersAsync(action, graph.Solution, ct))
                {
                    var label = $"{Symbols.TypeName(controller)}.{action.Name}";
                    routes.AddRange(Controllers.RoutesFor(controller, action, Host(graph.Solution, controller)).Select(route => new RouteHit(route, label, chain, needs, uses)));
                }
            }
            foreach (var hit in reach.EntryPoints)
            {
                var (needs, uses) = Seeded(hit);
                entryPoints.Add(new EntryHit(Symbols.Display(hit.Root), EntryPoint.Kind(hit.Root)!, Host(graph.Solution, hit.Root), [.. hit.Chain.Select(Symbols.Display)], needs, uses));
            }
        }

        (Rules Needs, Rules Uses) Seeded(Hit hit) => seed is { } rule ? (hit.Needs.With(rule), hit.Uses.With(rule)) : (hit.Needs, hit.Uses);

        // Grouped by reason; a change whose only dead end is itself is named by the reason alone.
        List<Finding> Findings(bool ignored) =>
        [
            .. deadEnds.Where(d => d.Ignored == ignored)
                .GroupBy(d => d.Reason)
                .OrderBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => new Finding(g.Key, starts is [var only] && g.All(d => SymbolIdentity.Instance.Equals(d.Symbol, only))
                    ? []
                    : [.. g.Select(d => Symbols.Display(d.Symbol)).Distinct().Order(StringComparer.Ordinal)])),
        ];
        var untraced = Findings(ignored: false);
        if (depthLimited)
        {
            untraced.Add(new Finding("cut off at the maximum depth", []));
        }
        return new Impact(change, file, routes, entryPoints, untraced, Findings(ignored: true));
    }

    static string Host(Solution solution, ISymbol symbol) =>
        solution.GetDocument(symbol.Locations.FirstOrDefault(l => l.IsInSource)?.SourceTree)?.Project.Name ?? "?";

    Document? Find(Solution solution, string? path) =>
        path is null
            ? null
            : solution.GetDocumentIdsWithFilePath(Path.GetFullPath(Path.Combine(repoRoot, path))).Select(solution.GetDocument).FirstOrDefault(d => d is not null);

    static bool IsGlobal(string directive) => directive.StartsWith("global", StringComparison.Ordinal);

    static async Task<SyntaxNode?> RootAsync(Document? document, string? text, CancellationToken ct) =>
        document is not null ? await document.GetSyntaxRootAsync(ct)
        : text is not null ? await CSharpSyntaxTree.ParseText(text, cancellationToken: ct).GetRootAsync(ct)
        : null;
}
