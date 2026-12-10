using TraceRoute.Analysis;

namespace TraceRoute.Tracing.Sites;

/// <summary>Where a type's instances come from: <c>new</c>, a <c>typeof</c>, a generic argument (see <see cref="References.SitesAsync"/>).</summary>
public sealed class OriginSite : CodeSite
{
    public override string Description => "Code a type's instances come from.";

    public override IReadOnlyCollection<Type> Dependencies => [typeof(EfModelSite)];

    protected override bool Takes(SiteContext site) => site.TypeUsage && !site.AnyMention;
}
