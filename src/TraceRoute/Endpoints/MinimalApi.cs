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
        if (MapCallOf(lambda) is not { Expression: MemberAccessExpressionSyntax map } call || solution.GetDocument(lambda.SyntaxTree) is not { } document)
        {
            return [];
        }
        var model = (await document.GetSemanticModelAsync(ct))!;
        var template = call.ArgumentList.Arguments is [var first, ..] ? Text(first.Expression, model) : "";
        var prefixes = await PrefixesAsync(map.Expression, document, solution, 0, ct);
        return [.. prefixes.Select(p => new Route(Verbs[map.Name.Identifier.ValueText], Join(p.Prefix, template), p.Host)).Distinct()];
    }

    static InvocationExpressionSyntax? MapCallOf(SyntaxNode lambda) =>
        lambda is AnonymousFunctionExpressionSyntax { Parent: ArgumentSyntax { Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax call } } }
        && call.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: var name } && Verbs.ContainsKey(name)
            ? call
            : null;

    /// <summary>The prefixes endpoints mapped on <paramref name="builder"/> get, each with the project the chain starts in.</summary>
    static async Task<List<(string Prefix, string Host)>> PrefixesAsync(ExpressionSyntax builder, Document document, Solution solution, int depth, CancellationToken ct)
    {
        var model = (await document.GetSemanticModelAsync(ct))!;
        List<(string, string)> Here() => [("", document.Project.Name)];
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
    static async Task<List<(string Prefix, string Host)>> CallerPrefixesAsync(IMethodSymbol method, int ordinal, Solution solution, int depth, CancellationToken ct)
    {
        var found = new List<(string, string)>();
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

    static string Text(ExpressionSyntax expression, SemanticModel model) => model.GetConstantValue(expression).Value as string ?? "";

    static string Join(string prefix, string template) =>
        "/" + string.Join('/', new[] { prefix, template }.Select(p => p.Trim('/')).Where(p => p.Length > 0));
}
