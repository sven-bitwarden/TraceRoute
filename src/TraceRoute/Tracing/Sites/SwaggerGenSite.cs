using Microsoft.CodeAnalysis;
using TraceRoute.Endpoints;

namespace TraceRoute.Tracing.Sites;

/// <summary>
/// Code in Swashbuckle's <c>AddSwaggerGen</c> configure lambda: it runs when the host builds its Swagger document, so
/// the lambda is its caller, an entry point (<see cref="SwaggerDocument"/>), not the startup method around it.
/// </summary>
public sealed class SwaggerGenSite : SiteMethodology
{
    public override string Description => "Code in AddSwaggerGen's configuration reaches the host's Swagger document, not its startup.";

    public override Task<IReadOnlyList<ISymbol>?> RunAsync(SiteContext site, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ISymbol>?>(SwaggerDocument.ConfigurationAround(site.Node, site.Model) is { } lambda ? [lambda] : null);
}
