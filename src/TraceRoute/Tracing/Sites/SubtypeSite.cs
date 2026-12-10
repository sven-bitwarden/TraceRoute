using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using TraceRoute.Analysis;

namespace TraceRoute.Tracing.Sites;

/// <summary>
/// A type named in a base list: the derived type, or for a type argument there (<c>IUserRepository : IRepository&lt;User, Guid&gt;</c>),
/// the base's members that take one, where the derived type gets instances (see <see cref="References.HandedTo"/>).
/// </summary>
public sealed class SubtypeSite : SiteMethodology
{
    public override string Description => "A type named in a base list reaches the derived type, or the base's members that take it.";

    public override IReadOnlyCollection<Type> Dependencies => [typeof(RegistrationSite)];

    public override bool ShouldRun(SiteContext site) => site.TypeUsage && site.Node.FirstAncestorOrSelf<BaseListSyntax>()?.Parent is BaseTypeDeclarationSyntax;

    public override Task<IReadOnlyList<ISymbol>?> RunAsync(SiteContext site, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ISymbol>?>(References.HandedTo(site.Model, site.Node, ct) is { Count: > 0 } members
            ? members
            : [site.Model.GetDeclaredSymbol((BaseTypeDeclarationSyntax)site.Node.FirstAncestorOrSelf<BaseListSyntax>()!.Parent!, ct)!]);
}
