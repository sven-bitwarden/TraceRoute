using Microsoft.CodeAnalysis;
using TraceRoute.Analysis;

namespace TraceRoute.Tracing.Narrowings;

/// <summary>
/// A call on a value of the caller's own class type parameter (<c>data.ToToken()</c> in
/// <c>DataProtectorTokenFactory&lt;T&gt;.Protect</c>) is the caller as constructed for the walked type and its bases
/// that <c>T</c> allows, so its own callers are only those for that type (#7743: not every token's <c>Protect</c>).
/// </summary>
public sealed class TypeParameterNarrowing : NarrowingMethodology
{
    public override string Description => "A call on a generic class's own type parameter continues for the walked type only.";

    public override bool ShouldRun(StepCandidate step) =>
        !step.Settled && step.From.As is not null
        && step.Caller.Receiver is ITypeParameterSymbol { TypeParameterKind: TypeParameterKind.Type } parameter
        && step.Caller.Symbol.ContainingType is { IsGenericType: true } generic
        && SymbolIdentity.Instance.Equals(parameter.ContainingSymbol, generic.OriginalDefinition);

    public override void Run(StepCandidate step)
    {
        var parameter = (ITypeParameterSymbol)step.Caller.Receiver!;
        var definition = step.Caller.Symbol.ContainingType.OriginalDefinition;
        List<WalkNode> nodes = [.. Symbols.SelfAndBases(step.From.As!)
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
