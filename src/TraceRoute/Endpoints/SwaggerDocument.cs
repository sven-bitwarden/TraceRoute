using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace TraceRoute.Endpoints;

/// <summary>
/// The OpenAPI document Swashbuckle serves. Code that only <c>AddSwaggerGen</c>'s configure lambda runs (schema,
/// operation and document filters, operation ids) changes that document, not how the host handles requests, so it
/// reaches the document's route rather than the host's startup: CI fetches the document to see it still builds.
/// </summary>
public static class SwaggerDocument
{
    public const string Kind = "Swagger document";

    /// <summary>Swashbuckle's route when <c>UseSwagger</c> doesn't set <c>RouteTemplate</c>.</summary>
    const string DefaultTemplate = "swagger/{documentName}/swagger.json";

    /// <summary>Whether a symbol is a lambda configuring Swashbuckle's generator: it takes a <c>SwaggerGenOptions</c>.</summary>
    public static bool IsConfiguration(ISymbol symbol) =>
        symbol is IMethodSymbol { MethodKind: MethodKind.AnonymousFunction, Parameters: [{ Type.Name: "SwaggerGenOptions" }] };

    /// <summary>The generator's configure lambda a node is in, if any.</summary>
    public static IMethodSymbol? ConfigurationAround(SyntaxNode node, SemanticModel model) =>
        node.Ancestors().OfType<AnonymousFunctionExpressionSyntax>()
            .Select(f => model.GetSymbolInfo(f).Symbol).OfType<IMethodSymbol>().FirstOrDefault(IsConfiguration);

    /// <summary>"GET /template" of the document <paramref name="project"/> serves: <c>UseSwagger</c>'s <c>RouteTemplate</c>, or Swashbuckle's default.</summary>
    public static async Task<string> RouteAsync(Project? project, CancellationToken ct)
    {
        foreach (var document in project?.Documents ?? [])
        {
            if (!(await document.GetTextAsync(ct)).ToString().Contains("UseSwagger", StringComparison.Ordinal))
            {
                continue;
            }
            var template = (await document.GetSyntaxRootAsync(ct))!.DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Where(call => call.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "UseSwagger" })
                .SelectMany(call => call.DescendantNodes().OfType<AssignmentExpressionSyntax>())
                .Where(a => a.Left is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "RouteTemplate" } or IdentifierNameSyntax { Identifier.ValueText: "RouteTemplate" })
                .Select(a => (a.Right as LiteralExpressionSyntax)?.Token.ValueText).FirstOrDefault(t => t is not null);
            if (template is not null)
            {
                return $"GET /{template.TrimStart('/')}";
            }
        }
        return $"GET /{DefaultTemplate}";
    }
}
