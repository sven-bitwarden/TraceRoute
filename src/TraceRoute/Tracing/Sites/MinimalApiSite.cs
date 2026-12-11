using Microsoft.CodeAnalysis;
using TraceRoute.Endpoints;

namespace TraceRoute.Tracing.Sites;

/// <summary>
/// Code in a minimal-API handler lambda (<c>group.MapGet("{id}", (Guid id, Handler h) => h.Get(id))</c>): the
/// lambda is the route (<see cref="MinimalApi"/>), not the mapping method around it, which maps its other routes too.
/// </summary>
public sealed class MinimalApiSite : SiteMethodology
{
    public override string Description => "Code in a minimal-API handler lambda reaches that route, not every route its mapping method maps.";

    public override Task<IReadOnlyList<ISymbol>?> RunAsync(SiteContext site, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ISymbol>?>(MinimalApi.HandlerAround(site.Node, site.Model) is { } handler ? [handler] : null);
}
