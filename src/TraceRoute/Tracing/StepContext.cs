using Microsoft.CodeAnalysis;
using TraceRoute.Analysis;

namespace TraceRoute.Tracing;

/// <summary>A member the walk reached, and what the methodologies it depends on found for it.</summary>
public sealed class StepContext
{
    readonly MethodologyResult?[] _results;
    readonly TraceMethodology _viewer;

    internal StepContext(CallerGraph graph, ISymbol member, MethodologyResult?[] results, TraceMethodology viewer) =>
        (Graph, Member, _results, _viewer) = (graph, member, results, viewer);

    public CallerGraph Graph { get; }

    public ISymbol Member { get; }

    /// <summary>What <typeparamref name="T"/>, a methodology it depends on, found; null when it didn't run.</summary>
    public MethodologyResult? ResultOf<T>() where T : StepMethodology =>
        _viewer.Dependencies.Contains(typeof(T))
            ? _results[Methodologies.Get<T>().Index]
            : throw new InvalidOperationException($"{_viewer.Id} reads what {typeof(T).Name} found without depending on it.");

    /// <summary>Whether <typeparamref name="T"/>, a methodology it depends on, found callers: <c>Found&lt;CallSitesStep&gt;()</c> is "code calls it".</summary>
    public bool Found<T>() where T : StepMethodology => ResultOf<T>() is { Results.Count: > 0 };

    /// <summary>Whether what it depends on, directly or not, found callers: none means nothing else runs the member.</summary>
    public bool FoundAny => Methodologies.Before(_viewer).Any(m => _results[m.Index] is { Results.Count: > 0 });

    /// <summary>The member's own type, unless it's an action or entry point (where the walk stops looking for implicit callers) or a type.</summary>
    public INamedTypeSymbol? OwnerOfMember => Member is not INamedTypeSymbol && !CallerGraph.IsRoot(Member) ? Member.ContainingType : null;
}
