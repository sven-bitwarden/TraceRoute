using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace TraceRoute.Tracing.Steps;

/// <summary>
/// A static field or constant is read, without code naming it, wherever code lists its type's fields by reflection:
/// <c>typeof(FeatureFlagKeys).GetFields(...)</c> in <c>GetAllKeys</c> lists every feature flag, so adding, removing or
/// changing one changes what that lists (<c>GET /config</c>). Other uses of <c>typeof(T)</c> don't read its fields.
/// </summary>
public sealed class ReflectedFieldsStep : StepMethodology
{
    static readonly HashSet<string> FieldLookups = ["GetFields", "GetField", "GetMembers", "GetMember"];

    public override string Description => "A static field or constant reaches code that lists its type's fields by reflection (typeof(T).GetFields).";

    public override bool ShouldRun(StepContext context) =>
        context.Member is IFieldSymbol { IsStatic: true } or IFieldSymbol { IsConst: true } && context.Member.ContainingType.Locations.Any(l => l.IsInSource);

    public override async Task<MethodologyResult> RunAsync(StepContext context, CancellationToken ct)
    {
        var callers = new List<ISymbol>();
        foreach (var (document, position) in await context.Graph.References.NamedAsTypeAsync(context.Member.ContainingType, ct))
        {
            var root = (await document.GetSyntaxRootAsync(ct))!;
            if (root.FindToken(position).Parent?.FirstAncestorOrSelf<TypeOfExpressionSyntax>() is { Parent: MemberAccessExpressionSyntax { Parent: InvocationExpressionSyntax } access }
                && FieldLookups.Contains(access.Name.Identifier.ValueText))
            {
                callers.AddRange(await context.Graph.References.CallersAtAsync((await document.GetSemanticModelAsync(ct))!, position, ct));
            }
        }
        return Found(callers);
    }
}
