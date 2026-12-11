using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Operations;

namespace TraceRoute.Endpoints;

/// <summary>
/// Minimal-API routes: a handler lambda passed to <c>MapGet</c>/<c>MapPost</c>/... is the route, like an action. Its
/// template is the call's, after the prefixes of the <c>MapGroup</c> calls its builder comes from, followed back through
/// locals, calls that return their builder (<c>WithPamDefaults()</c>) and the callers of the method that gets the builder
/// as a parameter; its host is the project where that chain starts (Api's startup, for a library's endpoints).
/// A handler passed as a method group isn't a route: its mapping method stays the entry point.
/// </summary>
public static class MinimalApi
{
    /// <summary>The kind of the entry point that maps minimal-API routes (see <see cref="EntryPoint.Kind"/>).</summary>
    public const string Kind = "minimal API";

    static readonly Dictionary<string, string> Verbs = new()
    {
        ["MapGet"] = "GET", ["MapPost"] = "POST", ["MapPut"] = "PUT", ["MapDelete"] = "DELETE", ["MapPatch"] = "PATCH",
    };

    /// <summary>How far back through callers a builder's prefixes are followed.</summary>
    const int MaxDepth = 8;

    public static bool IsHandler(ISymbol symbol) =>
        symbol is IMethodSymbol { MethodKind: MethodKind.AnonymousFunction, DeclaringSyntaxReferences: [var syntax, ..] } && MapCallOf(syntax.GetSyntax()) is not null;

    /// <summary>The handler lambda a node is in, if any.</summary>
    public static IMethodSymbol? HandlerAround(SyntaxNode node, SemanticModel model) =>
        node.Ancestors().OfType<AnonymousFunctionExpressionSyntax>().FirstOrDefault(l => MapCallOf(l) is not null) is { } lambda
            ? model.GetSymbolInfo(lambda).Symbol as IMethodSymbol
            : null;

    /// <summary>The routes a handler serves: one per host and prefix its builder can come from.</summary>
    public static async Task<List<Route>> RoutesAsync(IMethodSymbol handler, Solution solution, CancellationToken ct)
    {
        var lambda = await handler.DeclaringSyntaxReferences[0].GetSyntaxAsync(ct);
        return MapCallOf(lambda) is { } call && solution.GetDocument(lambda.SyntaxTree) is { } document ? await RoutesOfAsync(call, document, solution, ct) : [];
    }

    /// <summary>
    /// Every route a mapping method maps: its own <c>MapGet</c>/... calls (whatever the handler) and those of the
    /// mapping methods of the solution it calls (<c>MapGroup("/leases").MapLeaseEndpoints()</c>), up to 8 deep. A mapper
    /// that only builds a group and returns it maps what its calling mappers map.
    /// </summary>
    public static async Task<List<Route>> RoutesMappedByAsync(IMethodSymbol mapper, Solution solution, CancellationToken ct)
    {
        var routes = new List<Route>();
        var seen = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        async Task VisitAsync(IMethodSymbol method, int depth)
        {
            if (depth > MaxDepth || !seen.Add(method.OriginalDefinition))
            {
                return;
            }
            foreach (var syntax in method.OriginalDefinition.DeclaringSyntaxReferences)
            {
                var node = await syntax.GetSyntaxAsync(ct);
                if (solution.GetDocument(node.SyntaxTree) is not { } document)
                {
                    continue;
                }
                var model = (await document.GetSemanticModelAsync(ct))!;
                foreach (var call in node.DescendantNodes().OfType<InvocationExpressionSyntax>())
                {
                    if (call.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: var name } && Verbs.ContainsKey(name))
                    {
                        routes.AddRange(await RoutesOfAsync(call, document, solution, ct));
                    }
                    else if (model.GetSymbolInfo(call, ct).Symbol is IMethodSymbol called && (called.ReducedFrom ?? called) is var callee
                             && callee.Locations.Any(l => l.IsInSource) && EntryPoint.Kind(callee) == Kind)
                    {
                        await VisitAsync(callee, depth + 1);
                    }
                }
            }
        }
        await VisitAsync(mapper, 0);
        // A group factory (MapOrganizationScopedGroup) maps nothing itself: its callers map their routes on the group it returns.
        if (routes.Count == 0 && mapper.ReturnType.Name == "RouteGroupBuilder")
        {
            foreach (var location in (await SymbolFinder.FindReferencesAsync(mapper.OriginalDefinition, solution, ct)).SelectMany(r => r.Locations))
            {
                var node = (await location.Location.SourceTree!.GetRootAsync(ct)).FindNode(location.Location.SourceSpan, getInnermostNodeForTie: true);
                if (node.FirstAncestorOrSelf<MethodDeclarationSyntax>() is { } declaration
                    && (await location.Document.GetSemanticModelAsync(ct))!.GetDeclaredSymbol(declaration, ct) is IMethodSymbol caller && EntryPoint.Kind(caller) == Kind)
                {
                    await VisitAsync(caller, 1);
                }
            }
        }
        return [.. routes.Distinct()];
    }

    /// <summary>Every route the solution maps (whatever the handler): where a controller's route can move to.</summary>
    public static async Task<List<Route>> AllAsync(Solution solution, CancellationToken ct)
    {
        var routes = new List<Route>();
        foreach (var document in solution.Projects.SelectMany(p => p.Documents))
        {
            var text = (await document.GetTextAsync(ct)).ToString();
            if (!Verbs.Keys.Any(verb => text.Contains(verb, StringComparison.Ordinal)))
            {
                continue;
            }
            foreach (var call in (await document.GetSyntaxRootAsync(ct))!.DescendantNodes().OfType<InvocationExpressionSyntax>()
                         .Where(c => c.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: var name } && Verbs.ContainsKey(name)))
            {
                routes.AddRange(await RoutesOfAsync(call, document, solution, ct));
            }
        }
        return [.. routes.Distinct()];
    }

    /// <summary>
    /// The <c>Map*</c> methods from outside the solution a project calls (<c>MapVersionEndpoint</c> from a package), and
    /// those that don't bind: their routes don't show in source.
    /// </summary>
    public static async Task<HashSet<string>> ExternalMappersAsync(Project project, CancellationToken ct)
    {
        var mappers = new HashSet<string>();
        foreach (var document in project.Documents)
        {
            if (!(await document.GetTextAsync(ct)).ToString().Contains(".Map", StringComparison.Ordinal))
            {
                continue;
            }
            var model = (await document.GetSemanticModelAsync(ct))!;
            foreach (var call in (await document.GetSyntaxRootAsync(ct))!.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (call.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: var name } && name.StartsWith("Map", StringComparison.Ordinal))
                {
                    switch (model.GetSymbolInfo(call, ct).Symbol)
                    {
                        case IMethodSymbol method when !method.Locations.Any(l => l.IsInSource):
                            mappers.Add((method.ReducedFrom ?? method).OriginalDefinition.ToDisplayString());
                            break;
                        case null:
                            mappers.Add(name);
                            break;
                    }
                }
            }
        }
        return mappers;
    }

    static async Task<List<Route>> RoutesOfAsync(InvocationExpressionSyntax call, Document document, Solution solution, CancellationToken ct)
    {
        var map = (MemberAccessExpressionSyntax)call.Expression;
        var model = (await document.GetSemanticModelAsync(ct))!;
        var template = call.ArgumentList.Arguments is [var first, ..] ? Text(first.Expression, model) : "";
        var prefixes = await PrefixesAsync(map.Expression, document, solution, 0, ct);
        // A chain that starts in a library (an offline OpenAPI generator's data source) isn't a host when one starts in an executable.
        if (prefixes.Any(p => IsExecutable(p.Host)))
        {
            prefixes = [.. prefixes.Where(p => IsExecutable(p.Host))];
        }
        return [.. prefixes.Select(p => new Route(Verbs[map.Name.Identifier.ValueText], Join(p.Prefix, template), p.Host.Name)).Distinct()];
    }

    static InvocationExpressionSyntax? MapCallOf(SyntaxNode lambda) =>
        lambda is AnonymousFunctionExpressionSyntax { Parent: ArgumentSyntax { Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax call } } }
        && call.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: var name } && Verbs.ContainsKey(name)
            ? call
            : null;

    /// <summary>The prefixes endpoints mapped on <paramref name="builder"/> get, each with the project the chain starts in.</summary>
    static async Task<List<(string Prefix, Project Host)>> PrefixesAsync(ExpressionSyntax builder, Document document, Solution solution, int depth, CancellationToken ct)
    {
        var model = (await document.GetSemanticModelAsync(ct))!;
        List<(string, Project)> Here() => [("", document.Project)];
        switch (builder)
        {
            case ParenthesizedExpressionSyntax parenthesized:
                return await PrefixesAsync(parenthesized.Expression, document, solution, depth, ct);
            case InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "MapGroup" } group } call:
                var prefix = call.ArgumentList.Arguments is [var first, ..] ? Text(first.Expression, model) : "";
                return [.. (await PrefixesAsync(group.Expression, document, solution, depth, ct)).Select(p => (Join(p.Prefix, prefix), p.Host))];
            case InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax configured }:
                return await PrefixesAsync(configured.Expression, document, solution, depth, ct); // returns the builder it's called on
            case IdentifierNameSyntax name:
                switch (model.GetSymbolInfo(name, ct).Symbol)
                {
                    case ILocalSymbol { DeclaringSyntaxReferences: [var local] } when await local.GetSyntaxAsync(ct) is VariableDeclaratorSyntax { Initializer.Value: var value }:
                        return await PrefixesAsync(value, document, solution, depth, ct);
                    case IParameterSymbol { ContainingSymbol: IMethodSymbol { MethodKind: MethodKind.Ordinary } method } parameter when depth < MaxDepth:
                        var callers = await CallerPrefixesAsync(method, parameter.Ordinal, solution, depth, ct);
                        return callers.Count > 0 ? callers : Here();
                }
                break;
        }
        return Here();
    }

    /// <summary>The prefixes of the builders the callers of <paramref name="method"/> pass it as its parameter at <paramref name="ordinal"/>.</summary>
    static async Task<List<(string Prefix, Project Host)>> CallerPrefixesAsync(IMethodSymbol method, int ordinal, Solution solution, int depth, CancellationToken ct)
    {
        var found = new List<(string, Project)>();
        foreach (var location in (await SymbolFinder.FindReferencesAsync(method.OriginalDefinition, solution, ct)).SelectMany(r => r.Locations))
        {
            var node = (await location.Location.SourceTree!.GetRootAsync(ct)).FindNode(location.Location.SourceSpan, getInnermostNodeForTie: true);
            var model = await location.Document.GetSemanticModelAsync(ct);
            // The operation puts an extension method's receiver first, however it's called.
            if (node.FirstAncestorOrSelf<InvocationExpressionSyntax>() is { } call && model!.GetOperation(call, ct) is IInvocationOperation invocation
                && invocation.Arguments.FirstOrDefault(a => a.Parameter?.Ordinal == ordinal)?.Value.Syntax is ExpressionSyntax argument)
            {
                found.AddRange(await PrefixesAsync(argument, location.Document, solution, depth + 1, ct));
            }
        }
        return found;
    }

    static bool IsExecutable(Project project) => project.CompilationOptions?.OutputKind is OutputKind.ConsoleApplication or OutputKind.WindowsApplication;

    static string Text(ExpressionSyntax expression, SemanticModel model) => model.GetConstantValue(expression).Value as string ?? "";

    static string Join(string prefix, string template) =>
        "/" + string.Join('/', new[] { prefix, template }.Select(p => p.Trim('/')).Where(p => p.Length > 0));
}
