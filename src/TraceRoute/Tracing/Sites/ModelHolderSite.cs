using Microsoft.CodeAnalysis;

namespace TraceRoute.Tracing.Sites;

/// <summary>A type of an instance property or field: a model holding one. What serializes or binds the holder reaches it, not who reads the property.</summary>
public sealed class ModelHolderSite : SiteMethodology
{
    public override string Description => "A type a model's property holds reaches what uses the model.";

    public override IReadOnlyCollection<Type> Dependencies => [typeof(AttributeArgumentSite)];

    public override bool ShouldRun(SiteContext site) => site.TypeUsage && site.Holder is not null;

    public override Task<IReadOnlyList<ISymbol>?> RunAsync(SiteContext site, CancellationToken ct) => Task.FromResult<IReadOnlyList<ISymbol>?>([site.Holder!]);
}
