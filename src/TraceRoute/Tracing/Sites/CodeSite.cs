using Microsoft.CodeAnalysis;

namespace TraceRoute.Tracing.Sites;

/// <summary>The member whose code is at the site: the last site methodologies, which differ only in what they say about it.</summary>
public abstract class CodeSite : SiteMethodology
{
    public sealed override bool ShouldRun(SiteContext site) => site.Code is not null && Takes(site);

    protected abstract bool Takes(SiteContext site);

    public sealed override Task<IReadOnlyList<ISymbol>?> RunAsync(SiteContext site, CancellationToken ct) => Task.FromResult<IReadOnlyList<ISymbol>?>([site.Code!]);
}
