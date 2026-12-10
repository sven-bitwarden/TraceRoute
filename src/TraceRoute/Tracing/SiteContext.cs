using Microsoft.CodeAnalysis;
using TraceRoute.Analysis;

namespace TraceRoute.Tracing;

/// <summary>A site naming the walked member, and what's around it.</summary>
public sealed class SiteContext
{
    internal SiteContext(CallerGraph graph, ISymbol member, Document document, SemanticModel model, int position, bool anyMention,
        (ITypeSymbol? Receiver, bool OnThis, IParameterSymbol? Parameter) receiver, CancellationToken ct)
    {
        (Graph, Member, Document, Model, Position, AnyMention) = (graph, member, document, model, position, anyMention);
        (Receiver, OnThis, Parameter) = receiver;
        Node = model.SyntaxTree.GetRoot(ct).FindToken(position).Parent!;
        (Code, Holder) = References.CodeAt(model, Node, position, ct);
    }

    public CallerGraph Graph { get; }

    /// <summary>The member the walk is on.</summary>
    public ISymbol Member { get; }

    /// <summary>A type: where its instances come from, or where code names it at all (<see cref="AnyMention"/>), not a call.</summary>
    public bool TypeUsage => Member is INamedTypeSymbol;

    /// <summary>Found by any mention of the type, after nothing else found its callers.</summary>
    public bool AnyMention { get; }

    public Document Document { get; }

    public SemanticModel Model { get; }

    public int Position { get; }

    /// <summary>The name at the site.</summary>
    public SyntaxNode Node { get; }

    /// <summary>The member whose code is at the site; null outside any member.</summary>
    public ISymbol? Code { get; }

    /// <summary>The type whose instance property or field the site is in (its type or initializer).</summary>
    public INamedTypeSymbol? Holder { get; }

    public ITypeSymbol? Receiver { get; }

    public bool OnThis { get; }

    public IParameterSymbol? Parameter { get; }
}
