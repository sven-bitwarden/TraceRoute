using Microsoft.CodeAnalysis;
using TraceRoute.Endpoints;

namespace TraceRoute.Tracing.Seeds;

/// <summary>A controller's own declaration (its <c>[Route]</c>, filters, base class) affects every action on it and on its subclasses.</summary>
public sealed class ControllerDeclarationSeed : MemberSeed
{
    public override string Description => "A controller's declaration reaches its actions and its subclasses'.";

    public override IReadOnlyCollection<Type> Dependencies => [typeof(ServiceRegistrationSeed)];

    protected override bool Applies(ChangeContext change) => change.Declared is INamedTypeSymbol type && Controllers.IsControllerLike(type);

    public override async Task<SeedResult?> RunAsync(ChangeContext change, CancellationToken ct) =>
        Starts(await Controllers.DeclaredActionsAsync((INamedTypeSymbol)change.Declared!, change.Graph.Solution, ct));
}
