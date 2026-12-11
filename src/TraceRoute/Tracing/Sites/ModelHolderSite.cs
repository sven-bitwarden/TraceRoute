using Microsoft.CodeAnalysis;

namespace TraceRoute.Tracing.Sites;

/// <summary>
/// A type of an instance property or field: a model holding one. What serializes or binds the holder reaches it, not who
/// reads the property. Except an EF context's <c>DbSet&lt;T&gt;</c>: its entities come from the queries that read the set,
/// not from every use of the context (#8969: a new entity property reached 540 routes through every repository).
/// </summary>
public sealed class ModelHolderSite : SiteMethodology
{
    public override string Description => "A type a model's property holds reaches what uses the model; an entity, what reads its DbSet.";

    public override bool ShouldRun(SiteContext site) => site.TypeUsage && site.Holder is not null;

    public override Task<IReadOnlyList<ISymbol>?> RunAsync(SiteContext site, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ISymbol>?>([site.Code is IPropertySymbol { Type: INamedTypeSymbol { Name: "DbSet", TypeArguments: [_] } } set ? set : site.Holder!]);
}
