using Microsoft.CodeAnalysis;
using TraceRoute.Analysis;

namespace TraceRoute.Tracing.Steps;

/// <summary>ASP.NET reads an attribute (its members, filters, binding metadata) for whatever it decorates.</summary>
public sealed class AttributeStep : StepMethodology
{
    public override string Description => "An attribute, or a member of one, runs for what it decorates.";

    public override bool ShouldRun(StepContext context) => AttributeOf(context) is not null;

    public override async Task<MethodologyResult> RunAsync(StepContext context, CancellationToken ct) =>
        Found(await context.Graph.DecoratedAsync(AttributeOf(context)!, ct));

    static INamedTypeSymbol? AttributeOf(StepContext context) => context.Member is INamedTypeSymbol type
        ? Symbols.IsAttribute(type) ? type : null
        : context.OwnerOfMember is { } owner && Symbols.IsAttribute(owner) ? owner : null;
}
