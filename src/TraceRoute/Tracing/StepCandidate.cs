using Microsoft.CodeAnalysis;
using TraceRoute.Analysis;

namespace TraceRoute.Tracing;

/// <summary>A step from a node to one of its callers, and the nodes it leads to so far: the caller, as no type in particular.</summary>
public sealed class StepCandidate(PreparedNode from, Caller caller)
{
    public WalkNode From => from.Node;

    public Caller Caller => caller;

    public List<WalkNode> Nodes { get; set; } = [new(caller.Symbol, null)];

    /// <summary>A narrowing decided the step: the ones after it leave it alone.</summary>
    public bool Settled { get; private set; }

    public void Settle(IEnumerable<WalkNode> nodes) => (Nodes, Settled) = ([.. nodes], true);

    /// <summary>
    /// Whether an object of <paramref name="type"/> can be the walked one: closed-world when the solution knows every
    /// subtype of <see cref="WalkNode.As"/>, otherwise any type that's a base or subtype of it, or an unsealed interface pair.
    /// </summary>
    public bool CanBe(ITypeSymbol type) => from.RuntimeTypes is not { } runtimeTypes
        ? Symbols.CanBeBoth(type, From.As!)
        : type is not INamedTypeSymbol { TypeKind: not TypeKind.Error } named || runtimeTypes.Any(t => Symbols.IsBase(named, t));
}
