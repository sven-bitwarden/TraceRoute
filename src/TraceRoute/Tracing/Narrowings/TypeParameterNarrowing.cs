using Microsoft.CodeAnalysis;
using TraceRoute.Analysis;

namespace TraceRoute.Tracing.Narrowings;

/// <summary>
/// A call on a value of the caller's own class type parameter (<c>data.ToToken()</c> in
/// <c>DataProtectorTokenFactory&lt;T&gt;.Protect</c>, <c>obj.SetNewId()</c> in <c>Repository&lt;T, TId&gt;.CreateAsync</c>)
/// is the caller as constructed for the types the walked code can run as, and their bases, so its own callers are only
/// those for that type (#7743: not every token's <c>Protect</c>; #8001: not every repository's <c>CreateAsync</c>).
/// Without a known runtime type, an instance member runs as its own type or a subtype. An abstract class runs as its
/// subclasses, so its constructions are theirs whose argument is such a type (<c>Repository&lt;Lease, EfLease, Guid&gt;</c>):
/// substituting the one parameter left the others open, and an open <c>T</c> unifies with every repository (EF's
/// <c>entity.Id</c> on <c>TEntity</c>). Other classes are constructed with the type, where <c>T</c>'s constraints allow it.
/// </summary>
public sealed class TypeParameterNarrowing : NarrowingMethodology
{
    public override string Description => "A call on a generic class's own type parameter continues for the walked type only.";

    public override async Task PrepareAsync(PreparedNode node, CallerGraph graph, CancellationToken ct)
    {
        if (RunsAs(node.Node) is not { } type)
        {
            return;
        }
        node.RunsAs = await graph.RuntimeTypesAsync(type, ct) ?? [type];
        foreach (var generic in node.Callers.Select(GenericOfReceiver).OfType<INamedTypeSymbol>().Where(g => g.IsAbstract).Distinct<INamedTypeSymbol>(SymbolIdentity.Instance))
        {
            node.Subclassed[generic] = await graph.SubclassedAsync(generic, ct);
        }
    }

    static INamedTypeSymbol? RunsAs(WalkNode node) =>
        node.As ?? (node.Symbol is { IsStatic: false } and not INamedTypeSymbol ? node.Symbol.ContainingType : null);

    /// <summary>The generic class definition the call is in, when its receiver is one of that class's type parameters.</summary>
    static INamedTypeSymbol? GenericOfReceiver(Caller caller) =>
        caller.Receiver is ITypeParameterSymbol { TypeParameterKind: TypeParameterKind.Type } parameter
        && caller.Symbol.ContainingType is { IsGenericType: true } generic
        && SymbolIdentity.Instance.Equals(parameter.ContainingSymbol, generic.OriginalDefinition)
            ? generic.OriginalDefinition
            : null;

    public override bool ShouldRun(StepCandidate step) =>
        !step.Settled && RunsAs(step.From) is not null && GenericOfReceiver(step.Caller) is not null;

    public override void Run(StepCandidate step)
    {
        var parameter = (ITypeParameterSymbol)step.Caller.Receiver!;
        var definition = GenericOfReceiver(step.Caller)!;
        var types = step.RunsAs.SelectMany(Symbols.SelfAndBases).ToHashSet<ISymbol>(SymbolIdentity.Instance);
        var constructions = step.Subclassed(definition) is { } subclassed
            ? subclassed.Where(c => c.TypeArguments[parameter.Ordinal] is var argument && (argument is ITypeParameterSymbol || types.Contains(argument)))
            : types.OfType<INamedTypeSymbol>().Where(t => parameter.ConstraintTypes.All(c => c is not INamedTypeSymbol constraint || Symbols.IsBase(constraint, t)))
                .Select(t => definition.Construct([.. definition.TypeParameters.Select(p => p.Ordinal == parameter.Ordinal ? t : (ITypeSymbol)p)]));
        List<WalkNode> nodes = [.. constructions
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
