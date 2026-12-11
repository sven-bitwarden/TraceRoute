using Microsoft.CodeAnalysis;
using TraceRoute.Analysis;
using TraceRoute.Endpoints;

namespace TraceRoute.Tracing.Steps;

/// <summary>
/// A minimal-API handler lambda is mapped by the method around it, which is an entry point (it maps the route), as
/// an action's walk goes on past the action.
/// </summary>
public sealed class MinimalApiMapperStep : StepMethodology
{
    public override string Description => "A minimal-API handler lambda is mapped by the method around it.";

    public override bool ShouldRun(StepContext context) => MinimalApi.IsHandler(context.Member);

    public override Task<MethodologyResult> RunAsync(StepContext context, CancellationToken ct) =>
        Task.FromResult(Found(Symbols.Member(context.Member.ContainingSymbol) is { } mapper ? [mapper] : []));
}
