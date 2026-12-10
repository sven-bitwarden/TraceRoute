using Microsoft.CodeAnalysis;
using TraceRoute.Analysis;

namespace TraceRoute.Tracing.Seeds;

/// <summary>Any other type's declaration (base list, attributes, primary constructor) affects whatever uses its members, or the type itself.</summary>
public sealed class TypeDeclarationSeed : MemberSeed
{
    public override string Description => "A type's declaration reaches what uses its members.";

    public override IReadOnlyCollection<Type> Dependencies => [typeof(AddedInterfaceSeed)];

    protected override bool Applies(ChangeContext change) => change.Declared is INamedTypeSymbol;

    public override Task<SeedResult?> RunAsync(ChangeContext change, CancellationToken ct) =>
        Task.FromResult<SeedResult?>(Starts(Symbols.DeclaredMembers((INamedTypeSymbol)change.Declared!) is { Count: > 0 } members ? members : [change.Declared!]));
}
