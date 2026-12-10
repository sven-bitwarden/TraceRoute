using Microsoft.CodeAnalysis;
using TraceRoute.Analysis;
using TraceRoute.Endpoints;

namespace TraceRoute.Tracing.Steps;

/// <summary>
/// A type nothing names (registered by scanning) with a framework generic base runs for the base's first type
/// argument, what the framework dispatches on: <c>AuthorizationHandler&lt;TRequirement, TResource&gt;</c> wherever the
/// requirement is used, a validator or converter wherever its model is. The others only come along.
/// </summary>
public sealed class FrameworkArgumentStep : StepMethodology
{
    public override string Description => "A type with a framework generic base, which code doesn't name, runs where its type argument is used.";

    public override IReadOnlyCollection<Type> Dependencies => [typeof(CallSitesStep)];

    public override bool ShouldRun(StepContext context) =>
        context.Member is INamedTypeSymbol type && !Symbols.IsAttribute(type) && !Controllers.IsControllerLike(type) && !context.Found<CallSitesStep>();

    public override Task<MethodologyResult> RunAsync(StepContext context, CancellationToken ct)
    {
        var type = (INamedTypeSymbol)context.Member;
        return Task.FromResult(Found(Symbols.SelfAndBases(type).Skip(1).Concat(type.AllInterfaces)
            .Where(b => b.IsGenericType && !b.Locations.Any(l => l.IsInSource))
            .SelectMany(b => b.TypeArguments.Take(1).OfType<INamedTypeSymbol>())
            .Where(argument => argument.Locations.Any(l => l.IsInSource) && !SymbolIdentity.Instance.Equals(argument, type))
            .Distinct(SymbolIdentity.Instance)));
    }
}
