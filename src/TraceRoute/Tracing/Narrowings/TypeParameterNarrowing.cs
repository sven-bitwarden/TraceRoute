using Microsoft.CodeAnalysis;
using TraceRoute.Analysis;

namespace TraceRoute.Tracing.Narrowings;

/// <summary>
/// A call on a value of the caller's own class type parameter (<c>data.ToToken()</c> in
/// <c>DataProtectorTokenFactory&lt;T&gt;.Protect</c>, <c>obj.SetNewId()</c> in <c>Repository&lt;T, TId&gt;.CreateAsync</c>)
/// is the caller as constructed for the types the walked code can run as, and their bases, that <c>T</c> allows, so its
/// own callers are only those for that type (#7743: not every token's <c>Protect</c>; #8001: not every repository's
/// <c>CreateAsync</c>). Without a known runtime type, an instance member runs as its own type or a subtype.
/// </summary>
public sealed class TypeParameterNarrowing : NarrowingMethodology
{
    public override string Description => "A call on a generic class's own type parameter continues for the walked type only.";

    public override async Task PrepareAsync(PreparedNode node, CallerGraph graph, CancellationToken ct)
    {
        if (RunsAs(node.Node) is { } type)
        {
            node.RunsAs = await graph.RuntimeTypesAsync(type, ct) ?? [type];
        }
    }

    static INamedTypeSymbol? RunsAs(WalkNode node) =>
        node.As ?? (node.Symbol is { IsStatic: false } and not INamedTypeSymbol ? node.Symbol.ContainingType : null);

    public override bool ShouldRun(StepCandidate step) =>
        !step.Settled && RunsAs(step.From) is not null
        && step.Caller.Receiver is ITypeParameterSymbol { TypeParameterKind: TypeParameterKind.Type } parameter
        && step.Caller.Symbol.ContainingType is { IsGenericType: true } generic
        && SymbolIdentity.Instance.Equals(parameter.ContainingSymbol, generic.OriginalDefinition);

    public override void Run(StepCandidate step)
    {
        var parameter = (ITypeParameterSymbol)step.Caller.Receiver!;
        var definition = step.Caller.Symbol.ContainingType.OriginalDefinition;
        List<WalkNode> nodes = [.. step.RunsAs.SelectMany(Symbols.SelfAndBases).Distinct(SymbolIdentity.Instance).OfType<INamedTypeSymbol>()
            .Where(t => parameter.ConstraintTypes.All(c => c is not INamedTypeSymbol constraint || Symbols.IsBase(constraint, t)))
            .Select(t => definition.Construct([.. definition.TypeParameters.Select(p => SymbolIdentity.Instance.Equals(p, parameter) ? t : (ITypeSymbol)p)]))
            .Select(constructed => constructed.GetMembers(step.Caller.Symbol.Name).FirstOrDefault(m => SymbolIdentity.Instance.Equals(m.OriginalDefinition, step.Caller.Symbol.OriginalDefinition)))
            .OfType<ISymbol>()
            .Select(member => new WalkNode(member, null))];
        if (nodes.Count > 0)
        {
            step.Settle(nodes);
        }
        else
        {
            step.FilterOut(this); // no type the parameter allows: as without this narrowing, the receiver narrowing decides
        }
    }
}
