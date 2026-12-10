namespace TraceRoute.Tracing.Sites;

/// <summary>A call by name, on the member's own type or a subtype (or on an unknown receiver).</summary>
public sealed class CallSite : CodeSite
{
    public override string Description => "A call by name.";

    public override IReadOnlyCollection<Type> Dependencies => [typeof(DispatchSite)];

    protected override bool Takes(SiteContext site) => !site.TypeUsage;
}
