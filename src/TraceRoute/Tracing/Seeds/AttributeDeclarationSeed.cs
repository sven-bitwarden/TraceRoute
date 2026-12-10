using Microsoft.CodeAnalysis;
using TraceRoute.Analysis;

namespace TraceRoute.Tracing.Seeds;

/// <summary>An attribute's own declaration (its base class, <c>[AttributeUsage]</c>) affects whatever it decorates.</summary>
public sealed class AttributeDeclarationSeed : MemberSeed
{
    public override string Description => "An attribute's declaration reaches what it decorates.";

    public override IReadOnlyCollection<Type> Dependencies => [typeof(ControllerDeclarationSeed)];

    protected override bool Applies(ChangeContext change) => change.Declared is INamedTypeSymbol type && Symbols.IsAttribute(type);

    public override async Task<SeedResult?> RunAsync(ChangeContext change, CancellationToken ct) =>
        Starts(await change.Graph.DecoratedAsync((INamedTypeSymbol)change.Declared!, ct));
}
