using Microsoft.CodeAnalysis;
using TraceRoute.Analysis;

namespace TraceRoute.Tracing.Seeds;

/// <summary>An EF model configuration change reaches the queries of the entities its statements map (see <see cref="References.MappedByAsync"/>).</summary>
public sealed class EfConfigurationSeed : MemberSeed
{
    public override string Description => "An EF model configuration change reaches the queries of the entities it maps.";

    public override IReadOnlyCollection<Type> Dependencies => [typeof(ConstructorDependenciesSeed)];

    protected override bool Applies(ChangeContext change) => change.Declared is { } declared && EfModel.IsConfiguration(declared);

    public override async Task<SeedResult?> RunAsync(ChangeContext change, CancellationToken ct) =>
        await MappedAsync(change.Graph, change.Change, change.Model!, ct) switch
        {
            null => null,
            [] => Ignored("changes only EF indexes, entities that are gone, or properties only one side has"),
            var mapped => Starts(mapped),
        };

    /// <summary>What the statements an EF model configuration change adds or removes map; null when one maps the whole model.</summary>
    static async Task<IReadOnlyList<ISymbol>?> MappedAsync(CallerGraph graph, MemberChange change, SemanticModel model, CancellationToken ct)
    {
        if (MemberDiff.ChangedStatements(change.OldNode, change.NewNode, model) is not { } statements)
        {
            return null;
        }
        var mapped = new List<ISymbol>();
        foreach (var (statement, statementModel) in statements)
        {
            if (await graph.References.MappedByAsync(statement, statementModel, ct) is not { } symbols)
            {
                return null;
            }
            mapped.AddRange(symbols);
        }
        return [.. mapped.Distinct(SymbolIdentity.Instance)];
    }
}
