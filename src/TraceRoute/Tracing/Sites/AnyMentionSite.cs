namespace TraceRoute.Tracing.Sites;

/// <summary>Code that names a type nothing else reaches (see <see cref="Steps.MentionsStep"/>).</summary>
public sealed class AnyMentionSite : CodeSite
{
    public override string Description => "Code that names a type nothing else reaches.";

    public override IReadOnlyCollection<Type> Dependencies => [typeof(OriginSite)];

    protected override bool Takes(SiteContext site) => site.TypeUsage && site.AnyMention;
}
