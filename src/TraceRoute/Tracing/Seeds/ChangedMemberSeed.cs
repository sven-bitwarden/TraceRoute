using TraceRoute.Analysis;

namespace TraceRoute.Tracing.Seeds;

/// <summary>A changed member: the walk starts from it.</summary>
public sealed class ChangedMemberSeed : MemberSeed
{
    public override string Description => "A changed member reaches what calls it.";

    public override IReadOnlyCollection<Type> Dependencies => [typeof(TypeDeclarationSeed)];

    public override Task<SeedResult?> RunAsync(ChangeContext change, CancellationToken ct) =>
        Task.FromResult<SeedResult?>(Starts(Symbols.Member(change.Declared) is { } member ? [member] : []));
}
