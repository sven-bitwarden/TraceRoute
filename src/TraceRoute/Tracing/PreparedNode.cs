using Microsoft.CodeAnalysis;

namespace TraceRoute.Tracing;

/// <summary>A node about to be stepped from, and what narrowings prepared for it.</summary>
public sealed class PreparedNode(WalkNode node)
{
    public WalkNode Node => node;

    /// <summary>Every type an <see cref="WalkNode.As"/> object can have, when the solution knows them all (see <see cref="Narrowings.ClosedWorldNarrowing"/>).</summary>
    public IReadOnlyList<INamedTypeSymbol>? RuntimeTypes { get; set; }
}
