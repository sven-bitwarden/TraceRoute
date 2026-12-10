using Microsoft.CodeAnalysis;
using TraceRoute.Analysis;
using TraceRoute.Changes;

namespace TraceRoute.Tracing;

/// <summary>
/// One change to trace: a changed C# member (with its syntax, model and symbol, on the side it exists on), or a whole
/// file that isn't C#.
/// </summary>
public sealed class ChangeContext(MemberChange change, string file, CallerGraph graph, ChangedFiles files)
{
    public MemberChange Change => change;

    /// <summary>The repo-relative path of the changed file.</summary>
    public string File => file;

    /// <summary>The side the change is walked on: the base for a removed member, otherwise the head.</summary>
    public CallerGraph Graph => graph;

    /// <summary>Everything the change is part of.</summary>
    public ChangedFiles Files => files;

    /// <summary>For a C# member: its declaration (on its side), the model, and the symbol declared or enclosing it.</summary>
    public SyntaxNode? Node { get; init; }

    public SemanticModel? Model { get; init; }

    public ISymbol? Declared { get; init; }

    /// <summary>For a file that isn't C#: the file.</summary>
    public FileChange? FileChange { get; init; }
}
