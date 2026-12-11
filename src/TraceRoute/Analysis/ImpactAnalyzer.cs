using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using TraceRoute.Changes;
using TraceRoute.Endpoints;
using TraceRoute.Tracing;

namespace TraceRoute.Analysis;

/// <summary>
/// Diffs each changed C# file member by member and walks callers from every changed member, or from the C# that names a
/// changed SQL object, to the routes and entry points that reach it. Removed members are walked in the base solution,
/// everything else in the head solution.
/// </summary>
/// <param name="isExcluded">Takes a repo-relative path; its changes are counted, not traced.</param>
/// <param name="without">Methodologies switched off (see <see cref="CallerGraph"/>); a seed switched off leaves its changes to the next one.</param>
/// <param name="showFilteredOut">Also report what only steps a narrowing filtered out reach (see <see cref="CallerGraph"/>).</param>
public sealed class ImpactAnalyzer(
    Solution baseSolution, Solution headSolution, string repoRoot, Func<string, bool> isExcluded, int maxDepth, Rules without = default, bool showFilteredOut = false)
{
    public MethodologyTimings Timings { get; } = new();

    public async Task<ImpactReport> AnalyzeAsync(IReadOnlyList<FileChange> files, TextWriter progress, CancellationToken ct)
    {
        var diffs = new Dictionary<FileChange, Diff>(ReferenceEqualityComparer.Instance);
        foreach (var file in files.Where(f => ChangeSet.IsCSharp(f.Path)))
        {
            diffs[file] = await DiffAsync(file, ct);
        }
        var baseGraph = new CallerGraph(baseSolution, Properties(ChangeKind.Removed), without, Timings, showFilteredOut);
        var headGraph = new CallerGraph(headSolution, Properties(ChangeKind.Added), without, Timings, showFilteredOut);
        var changedFiles = new ChangedFiles(repoRoot, files);
        var traces = new List<Task<Impact>>();
        var outOfScope = 0;

        foreach (var file in files)
        {
            if (!ChangeSet.IsCSharp(file.Path))
            {
                if (!ChangeSet.IsSql(file.Path) && isExcluded(file.Path))
                {
                    outOfScope++;
                }
                else
                {
                    var change = new MemberChange(ChangeKind.Modified, Path.GetFileName(file.Path), null, null);
                    traces.Add(Logged(SeedAsync(new ChangeContext(change, file.Path, headGraph, changedFiles) { FileChange = file }, ct)));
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
                    traces.Add(Logged(TraceAsync(new ChangeContext(change, file.Path, graph, changedFiles) { Node = node }, owner, ct)));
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
        var impacts = await Task.WhenAll(traces);
        return new ImpactReport(impacts, outOfScope) { Deleted = await DeletedRoutesAsync(impacts, ct) };

        // Removed code is walked where it was, so its routes can be gone: those the base's controllers serve and nothing in the
        // head does, controller or minimal API (#8605 moved /alive and /now to MapGet). A host that starts calling a package's
        // mapper keeps its routes: #8134 and #8137 moved /version to WebEssentials' MapVersionEndpoint, which no source shows.
        // A minimal-API route that's gone is never marked, so its tests still run.
        async Task<IReadOnlySet<Route>> DeletedRoutesAsync(Impact[] impacts, CancellationToken ct)
        {
            var deleted = impacts.Where(i => i.Change.Kind == ChangeKind.Removed).SelectMany(i => i.Routes).Select(r => r.Route).ToHashSet();
            if (deleted.Count > 0)
            {
                var hosts = deleted.Select(r => r.Host).ToHashSet();
                deleted.IntersectWith(await Controllers.AllAsync(baseSolution, hosts, ct));
                deleted.ExceptWith(await Controllers.AllAsync(headSolution, hosts, ct));
            }
            if (deleted.Count > 0)
            {
                deleted.ExceptWith(await MinimalApi.AllAsync(headSolution, ct));
            }
            foreach (var host in deleted.Select(r => r.Host).Distinct().ToList())
            {
                if (headSolution.Projects.FirstOrDefault(p => p.Name == host) is not { } head
                    || baseSolution.Projects.FirstOrDefault(p => p.Name == host) is not { } old
                    || !(await MinimalApi.ExternalMappersAsync(head, ct)).IsSubsetOf(await MinimalApi.ExternalMappersAsync(old, ct)))
                {
                    deleted.RemoveWhere(r => r.Host == host);
                }
            }
            return deleted;
        }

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

    async Task<Impact> TraceAsync(ChangeContext change, Document document, CancellationToken ct)
    {
        var model = (await document.GetSemanticModelAsync(ct))!;
        return await SeedAsync(new ChangeContext(change.Change, change.File, change.Graph, change.Files)
        {
            Node = change.Node,
            Model = model,
            Declared = model.GetDeclaredSymbol(change.Node!, ct) ?? model.GetEnclosingSymbol(change.Node!.SpanStart, ct),
        }, ct);
    }

    /// <summary>The first seed that decides the change says where it starts, or why it doesn't.</summary>
    async Task<Impact> SeedAsync(ChangeContext change, CancellationToken ct)
    {
        foreach (var seed in Methodologies.Seeds.Where(s => !without.Has(s) && s.ShouldRun(change)))
        {
            if (await Timings.TimeAsync(seed, () => seed.RunAsync(change, ct), r => r?.Results.Count ?? 0) is not { } result)
            {
                continue;
            }
            return result.Ignored is { } ignored ? Impact.IgnoredBecause(change.Change, change.File, ignored)
                : result.NotTraced is { } notTraced ? Impact.NotTraced(change.Change, change.File, notTraced)
                : await ReachAsync(change.Graph, change.Change, change.File, [.. result.Starts], seed, ct);
        }
        return Impact.NotTraced(change.Change, change.File, "not traced: no seed takes it");
    }

    /// <param name="seed">How the change got to <paramref name="starts"/>.</param>
    async Task<Impact> ReachAsync(CallerGraph graph, MemberChange change, string file, IReadOnlyList<ISymbol> starts, SeedMethodology seed, CancellationToken ct)
    {
        var routes = new List<RouteHit>();
        var entryPoints = new List<EntryHit>();
        List<RouteHit>? filteredRoutes = showFilteredOut ? [] : null;
        List<EntryHit>? filteredEntryPoints = showFilteredOut ? [] : null;
        var deadEnds = new List<DeadEnd>();
        var depthLimited = false;
        foreach (var start in starts)
        {
            var reach = await graph.FindReachAsync(start, maxDepth, ct);
            deadEnds.AddRange(reach.DeadEnds);
            depthLimited |= reach.DepthLimited;
            await AddAsync(reach.Actions, reach.EntryPoints, routes, entryPoints);
            if (reach.FilteredOut is { } filtered)
            {
                await AddAsync(filtered.Actions, filtered.EntryPoints, filteredRoutes!, filteredEntryPoints!);
            }
        }

        async Task AddAsync(IReadOnlyList<Hit> actions, IReadOnlyList<Hit> entries, List<RouteHit> routeHits, List<EntryHit> entryHits)
        {
            foreach (var hit in actions)
            {
                var chain = hit.Chain.Select(Symbols.Display).ToList();
                var (needs, uses) = Seeded(hit);
                if (MinimalApi.IsHandler(hit.Root))
                {
                    routeHits.AddRange((await MinimalApi.RoutesAsync((IMethodSymbol)hit.Root, graph.Solution, ct)).Select(route => new RouteHit(route, Symbols.Display(hit.Root), chain, needs, uses)));
                    continue;
                }
                var action = (IMethodSymbol)hit.Root.OriginalDefinition;
                foreach (var controller in await Controllers.ExposingControllersAsync(action, graph.Solution, ct))
                {
                    var label = $"{Symbols.TypeName(controller)}.{action.Name}";
                    routeHits.AddRange(Controllers.RoutesFor(controller, action, Host(graph.Solution, controller)).Select(route => new RouteHit(route, label, chain, needs, uses)));
                }
            }
            foreach (var hit in entries)
            {
                var (needs, uses) = Seeded(hit);
                var kind = EntryPoint.Kind(hit.Root)!;
                if (kind == MinimalApi.Kind && !hit.OnlyThroughHandlers)
                {
                    // A mapper that changed, or code it runs while mapping (group filters), affects every route it maps.
                    var chain = hit.Chain.Select(Symbols.Display).ToList();
                    routeHits.AddRange((await MinimalApi.RoutesMappedByAsync((IMethodSymbol)hit.Root, graph.Solution, ct)).Select(route => new RouteHit(route, Symbols.Display(hit.Root), chain, needs, uses)));
                }
                var name = kind == SwaggerDocument.Kind ? await SwaggerDocument.RouteAsync(Project(graph.Solution, hit.Root), ct) : Symbols.Display(hit.Root);
                entryHits.Add(new EntryHit(name, kind, Host(graph.Solution, hit.Root), [.. hit.Chain.Select(Symbols.Display)], needs, uses));
            }
        }

        (Rules Needs, Rules Uses) Seeded(Hit hit) => (hit.Needs.With(seed), hit.Uses.With(seed));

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
        // A route another start reaches without a filtered step isn't filtered out.
        return new Impact(change, file, routes, entryPoints, untraced, Findings(ignored: true),
            filteredRoutes?.Where(f => !routes.Any(r => r.Route == f.Route)).ToList(),
            filteredEntryPoints?.Where(f => !entryPoints.Any(e => (e.Entry, e.Kind, e.Host) == (f.Entry, f.Kind, f.Host))).ToList());
    }

    static string Host(Solution solution, ISymbol symbol) => Project(solution, symbol)?.Name ?? "?";

    static Project? Project(Solution solution, ISymbol symbol) =>
        solution.GetDocument(symbol.Locations.FirstOrDefault(l => l.IsInSource)?.SourceTree)?.Project;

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
