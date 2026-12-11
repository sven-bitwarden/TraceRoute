using Microsoft.CodeAnalysis;
using TraceRoute.Analysis;

namespace TraceRoute.Tracing;

/// <summary>A step from a node to one of its callers, and the nodes it leads to so far: the caller, as no type in particular.</summary>
public sealed class StepCandidate(PreparedNode from, Caller caller)
{
    public WalkNode From => from.Node;

    public Caller Caller => caller;

    /// <summary>The types the walked code can run as (see <see cref="PreparedNode.RunsAs"/>).</summary>
    public IReadOnlyList<INamedTypeSymbol> RunsAs => from.RunsAs;

    /// <summary>The constructions of <paramref name="generic"/> its subclasses derive from, when it's abstract (see <see cref="PreparedNode.Subclassed"/>).</summary>
    public IReadOnlyList<INamedTypeSymbol>? Subclassed(INamedTypeSymbol generic) => from.Subclassed.GetValueOrDefault(generic);

    public List<WalkNode> Nodes { get; set; } = [new(caller.Symbol, null)];

    /// <summary>A narrowing decided the step: the ones after it leave it alone.</summary>
    public bool Settled { get; private set; }

    public void Settle(IEnumerable<WalkNode> nodes) => (Nodes, Settled) = ([.. nodes], true);

    /// <summary>The narrowing that filtered the step out, when the walk keeps such steps (see <see cref="PreparedNode.KeepFilteredOut"/>).</summary>
    public NarrowingMethodology? FilteredOutBy { get; private set; }

    /// <summary>
    /// Removes the step, or when the walk keeps what narrowings filter out, tags it and leaves its nodes. When the walked
    /// type ruled out <paramref name="type"/> only because the solution knows all its subtypes, the closed world filtered it.
    /// </summary>
    public void FilterOut(NarrowingMethodology by, ITypeSymbol? type = null)
    {
        if (!from.KeepFilteredOut)
        {
            Nodes = [];
            return;
        }
        FilteredOutBy ??= type is not null && from.RuntimeTypes is not null && Symbols.CanBeBoth(type, From.As!)
            ? Methodologies.Get<Narrowings.ClosedWorldNarrowing>()
            : by;
    }

    /// <summary>
    /// Whether an object of <paramref name="type"/> can be the walked one: closed-world when the solution knows every
    /// subtype of <see cref="WalkNode.As"/>, otherwise any type that's a base or subtype of it, or an unsealed interface pair.
    /// </summary>
    public bool CanBe(ITypeSymbol type) => from.RuntimeTypes is not { } runtimeTypes
        ? Symbols.CanBeBoth(type, From.As!)
        : type is not INamedTypeSymbol { TypeKind: not TypeKind.Error } named || runtimeTypes.Any(t => Symbols.IsBase(named, t));
}
