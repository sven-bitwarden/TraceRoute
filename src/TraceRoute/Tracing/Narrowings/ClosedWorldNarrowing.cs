using TraceRoute.Analysis;

namespace TraceRoute.Tracing.Narrowings;

/// <summary>
/// The types an object declared as a type of the solution's can have at run time: its subclasses and implementations
/// are all in the solution too. So a call on an <c>IAmazonSimpleEmailService</c> can't reach
/// <c>ApplicationCacheHostedService.Dispose</c>, though an open world would allow a subclass implementing both (#8349).
/// Runtime proxies (Castle, <c>DispatchProxy</c>) would break that; the server only uses them in tests.
/// </summary>
public sealed class ClosedWorldNarrowing : NarrowingMethodology
{
    public override string Id => "ClosedWorld";

    public override string Description => "The solution holds every subtype of its own types, so \"can be\" checks only those.";

    public override async Task PrepareAsync(PreparedNode node, CallerGraph graph, CancellationToken ct) =>
        node.RuntimeTypes = await graph.RuntimeTypesAsync(node.Node.As, ct);
}
