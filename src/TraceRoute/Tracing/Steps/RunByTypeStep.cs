using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using TraceRoute.Analysis;
using TraceRoute.Endpoints;

namespace TraceRoute.Tracing.Steps;

/// <summary>
/// An entry point also runs where code hands its type to the framework to run: a generic call whose type parameter
/// is constrained to an interface or base the type has (<c>TriggerJobNowAsync&lt;SendInvoicePriceMigrationJob&gt;()</c>,
/// <c>where T : IJob</c>), so the admin action that triggers a job reaches what the job runs. Unconstrained generic
/// calls (Dapper's <c>QueryAsync&lt;T&gt;</c>) only pass objects along.
/// </summary>
public sealed class RunByTypeStep : StepMethodology
{
    public override string Description => "An entry point runs where code hands its type to the framework: a generic call constrained to what the framework runs it as.";

    public override bool ShouldRun(StepContext context) =>
        context.Member is not INamedTypeSymbol && EntryPoint.Kind(context.Member) is not null && context.Member.ContainingType is not null;

    public override async Task<MethodologyResult> RunAsync(StepContext context, CancellationToken ct)
    {
        var type = context.Member.ContainingType;
        var callers = new List<ISymbol>();
        foreach (var (document, position) in await context.Graph.References.NamedAsTypeAsync(type, ct))
        {
            var model = (await document.GetSemanticModelAsync(ct))!;
            if ((await document.GetSyntaxRootAsync(ct))!.FindToken(position).Parent?.FirstAncestorOrSelf<TypeArgumentListSyntax>() is { Parent: GenericNameSyntax generic } arguments
                && model.GetSymbolInfo(generic, ct).Symbol is IMethodSymbol { TypeParameters.Length: > 0 } method
                && arguments.Arguments.IndexOf(a => a.Span.Contains(position)) is var index and >= 0
                && method.TypeParameters[index].ConstraintTypes.OfType<INamedTypeSymbol>().Any(c => Symbols.SelfAndBases(type).Concat(type.AllInterfaces).Contains(c.OriginalDefinition, SymbolIdentity.Instance)))
            {
                callers.AddRange(await context.Graph.References.CallersAtAsync(model, position, ct));
            }
        }
        return Found(callers);
    }
}
