using Microsoft.CodeAnalysis;
using TraceRoute.Analysis;

namespace TraceRoute.Tracing;

/// <summary>
/// A member in the walk, and the type of the object it runs as, when that's narrower than its declaring type. When
/// <c>Tokenable.Valid</c> calls the abstract <c>this.TokenIsValid()</c>, the walk from one override reaches
/// <c>Valid</c> as that override's type, and only calls to <c>Valid</c> on an object that can be that type count.
/// <paramref name="Passed"/> is set when the member gets that object as an argument instead (see <see cref="Narrowings.ParameterNarrowing"/>).
/// </summary>
public sealed record WalkNode(ISymbol Symbol, INamedTypeSymbol? As, Passing? Passed = null)
{
    public static readonly IEqualityComparer<WalkNode> Comparer = new NodeComparer();

    sealed class NodeComparer : IEqualityComparer<WalkNode>
    {
        public bool Equals(WalkNode? x, WalkNode? y) =>
            x is not null && y is not null && SymbolIdentity.Instance.Equals(x.Symbol, y.Symbol) && SymbolIdentity.Instance.Equals(x.As, y.As)
            && x.Passed?.Ordinal == y.Passed?.Ordinal && SymbolIdentity.Instance.Equals(x.Passed?.Type, y.Passed?.Type);

        public int GetHashCode(WalkNode node) => SymbolIdentity.Instance.GetHashCode(node.Symbol);
    }
}

/// <summary>The walked object reaches a method as the argument for its parameter at <paramref name="Ordinal"/>, and is a <paramref name="Type"/>.</summary>
public sealed record Passing(int Ordinal, INamedTypeSymbol Type);
