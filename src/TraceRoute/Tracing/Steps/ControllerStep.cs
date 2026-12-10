using Microsoft.CodeAnalysis;
using TraceRoute.Analysis;
using TraceRoute.Endpoints;

namespace TraceRoute.Tracing.Steps;

/// <summary>MVC creates a controller for each request to one of its actions (an <c>OnActionExecuting</c> override, a field nothing reads).</summary>
public sealed class ControllerStep : StepMethodology
{
    public override string Description => "A controller type is created for each of its actions.";

    public override bool ShouldRun(StepContext context) =>
        context.Member is INamedTypeSymbol type && !Symbols.IsAttribute(type) && Controllers.IsControllerLike(type);

    public override async Task<MethodologyResult> RunAsync(StepContext context, CancellationToken ct) =>
        Found(await Controllers.ActionsOnAsync((INamedTypeSymbol)context.Member, context.Graph.Solution, ct));
}
