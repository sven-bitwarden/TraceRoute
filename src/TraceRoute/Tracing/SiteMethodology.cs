using Microsoft.CodeAnalysis;

namespace TraceRoute.Tracing;

/// <summary>
/// Says whose code runs at a site where a step found the walked member named (see <see cref="Steps.CallSitesStep"/>):
/// a call in a method is that method, but a type named in a DI registration is what calls the service, one in a base
/// list is the derived type. The first site methodology, in the order <see cref="Methodologies"/> lists them, that takes a site decides it.
/// </summary>
public abstract class SiteMethodology : TraceMethodology
{
    public virtual bool ShouldRun(SiteContext site) => true;

    /// <summary>The members whose code runs the walked member at the site; null leaves the site to the next methodology.</summary>
    public abstract Task<IReadOnlyList<ISymbol>?> RunAsync(SiteContext site, CancellationToken ct);
}
