using Microsoft.CodeAnalysis;
using TraceRoute.Analysis;

namespace TraceRoute.Tracing.Sites;

/// <summary>A call made on a type the member's own type derives from: an interface, a base, or <c>this</c> in a base type.</summary>
public sealed class DispatchSite : CodeSite
{
    public override string Description => "A call through an interface or base type the member implements or overrides.";

    public override IReadOnlyCollection<Type> Dependencies => [typeof(AnyMentionSite)];

    protected override bool Takes(SiteContext site) =>
        !site.TypeUsage && (site.OnThis ? site.Code!.ContainingType : site.Receiver) is INamedTypeSymbol on
        && site.Member.ContainingType is { } own && !Symbols.IsBase(own, on);
}
