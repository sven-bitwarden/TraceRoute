using Microsoft.CodeAnalysis;
using TraceRoute.Analysis;

namespace TraceRoute.Tracing.Sites;

/// <summary>
/// A type named in a DI registration of a service of the solution's: DI hands it out as the service, so what calls that
/// is what uses it. Likewise code in the registration's factory lambda, which runs when DI creates the service.
/// </summary>
public sealed class RegistrationSite : SiteMethodology
{
    public override string Description => "A type a DI registration names, or code in its factory, reaches what calls the service it's registered as.";

    public override Task<IReadOnlyList<ISymbol>?> RunAsync(SiteContext site, CancellationToken ct) =>
        Task.FromResult((site.TypeUsage ? Registrations.Registering(site.Node, site.Model) : Registrations.CreatingInFactory(site.Node, site.Model)) is { } service
            ? Symbols.CalledOn(service) : null);
}
