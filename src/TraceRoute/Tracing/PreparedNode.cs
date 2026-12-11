using Microsoft.CodeAnalysis;
using TraceRoute.Analysis;

namespace TraceRoute.Tracing;

/// <summary>A node about to be stepped from, and what narrowings prepared for it.</summary>
/// <param name="KeepFilteredOut">
/// The walk shows what narrowings filter out (<c>--show-filtered-out</c>): a narrowing tags the steps it would remove
/// with <see cref="Step.FilteredOutBy"/> and the walk goes on through them.
/// </param>
public sealed class PreparedNode(WalkNode node, IReadOnlyList<Caller> callers, bool keepFilteredOut)
{
    public WalkNode Node => node;

    public IReadOnlyList<Caller> Callers => callers;

    public bool KeepFilteredOut => keepFilteredOut;

    /// <summary>Every type an <see cref="WalkNode.As"/> object can have, when the solution knows them all (see <see cref="Narrowings.ClosedWorldNarrowing"/>).</summary>
    public IReadOnlyList<INamedTypeSymbol>? RuntimeTypes { get; set; }

    /// <summary>
    /// The types the node's code can run as: its <see cref="WalkNode.As"/>, else an instance member's own type, with their
    /// subtypes in the solution (see <see cref="Narrowings.TypeParameterNarrowing"/>).
    /// </summary>
    public IReadOnlyList<INamedTypeSymbol> RunsAs { get; set; } = [];

    /// <summary>
    /// For an abstract generic class a caller belongs to, the constructions of it its subclasses derive from (see
    /// <see cref="Narrowings.TypeParameterNarrowing"/>).
    /// </summary>
    public Dictionary<INamedTypeSymbol, IReadOnlyList<INamedTypeSymbol>> Subclassed { get; } = new(SymbolIdentity.Instance);
}
