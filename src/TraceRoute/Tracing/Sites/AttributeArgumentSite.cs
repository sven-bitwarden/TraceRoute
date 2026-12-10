using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using TraceRoute.Endpoints;

namespace TraceRoute.Tracing.Sites;

/// <summary>A type named in an attribute on a type (<c>[TypeFilter(typeof(X))]</c>): the decorated type, or a controller's actions.</summary>
public sealed class AttributeArgumentSite : SiteMethodology
{
    public override string Description => "A type named in an attribute on a type reaches that type, or a controller's actions.";

    public override IReadOnlyCollection<Type> Dependencies => [typeof(SubtypeSite)];

    public override bool ShouldRun(SiteContext site) => site.TypeUsage && site.Node.FirstAncestorOrSelf<AttributeListSyntax>()?.Parent is BaseTypeDeclarationSyntax;

    public override async Task<IReadOnlyList<ISymbol>?> RunAsync(SiteContext site, CancellationToken ct) =>
        site.Model.GetDeclaredSymbol((BaseTypeDeclarationSyntax)site.Node.FirstAncestorOrSelf<AttributeListSyntax>()!.Parent!, ct) is not INamedTypeSymbol type ? null
        : Controllers.IsControllerLike(type) ? await Controllers.DeclaredActionsAsync(type, site.Graph.Solution, ct)
        : [type];
}
