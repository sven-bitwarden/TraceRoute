using Microsoft.CodeAnalysis;
using TraceRoute.Analysis;

namespace TraceRoute.Tracing.Steps;

/// <summary>An AutoMapper profile's constructor runs where code maps one of its types (see <see cref="AutoMapperMaps"/>).</summary>
public sealed class AutoMapperStep : StepMethodology
{
    public override string Description => "An AutoMapper profile's constructor runs where code maps one of its types.";

    public override bool ShouldRun(StepContext context) => AutoMapperMaps.IsProfileConstructor(context.Member);

    public override async Task<MethodologyResult> RunAsync(StepContext context, CancellationToken ct) =>
        Found(await context.Graph.AutoMapperMaps.MappingAsync((IMethodSymbol)context.Member, ct));
}
