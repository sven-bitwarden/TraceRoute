using Microsoft.CodeAnalysis;
using TraceRoute.Analysis;

namespace TraceRoute.Tracing.Sites;

/// <summary>
/// EF model configuration runs once, for the whole context; what a statement maps matters to the queries of its
/// entities (see <see cref="References.MappedByAsync"/>). A statement that maps the whole model is left to the code.
/// </summary>
public sealed class EfModelSite : SiteMethodology
{
    public override string Description => "Code in an EF model configuration statement reaches the queries of the entities it maps.";

    public override IReadOnlyCollection<Type> Dependencies => [typeof(ModelHolderSite)];

    public override bool ShouldRun(SiteContext site) => site.Code is { } code && EfModel.IsConfiguration(code) && EfModel.StatementOf(site.Node) is not null;

    public override async Task<IReadOnlyList<ISymbol>?> RunAsync(SiteContext site, CancellationToken ct) =>
        await site.Graph.References.MappedByAsync(EfModel.StatementOf(site.Node)!, site.Model, ct);
}
