using Microsoft.CodeAnalysis;

namespace TraceRoute.Tracing.Steps;

/// <summary>
/// A feature flag key, a constant of a <c>[FlagKeyCollection]</c> type, is listed by the SDK's
/// <c>IFeatureService.GetAll</c> without code naming it there (the SDK finds the keys by their attribute), so adding,
/// removing or changing one reaches what lists every flag (<c>GET /config</c>), besides the code that checks it.
/// </summary>
public sealed class FlagKeyStep : StepMethodology
{
    const string FeatureService = "Bitwarden.Server.Sdk.Features.IFeatureService";

    public override string Description => "A feature flag key reaches what lists every flag: the callers of IFeatureService.GetAll.";

    public override bool ShouldRun(StepContext context) =>
        context.Member is IFieldSymbol { IsConst: true } key && key.ContainingType.GetAttributes().Any(a => a.AttributeClass?.Name == "FlagKeyCollectionAttribute");

    public override async Task<MethodologyResult> RunAsync(StepContext context, CancellationToken ct)
    {
        foreach (var project in context.Graph.Solution.Projects)
        {
            if ((await project.GetCompilationAsync(ct))?.GetTypeByMetadataName(FeatureService) is { } service)
            {
                return Found(service.GetMembers("GetAll"));
            }
        }
        return Found([]);
    }
}
