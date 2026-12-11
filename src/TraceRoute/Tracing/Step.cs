namespace TraceRoute.Tracing;

/// <summary>A step of the walk to <paramref name="Node"/>, found by <paramref name="FoundBy"/>.</summary>
/// <param name="FilteredOutBy">The narrowing that would have removed it; set only when the walk shows what narrowings filter out.</param>
public readonly record struct Step(WalkNode Node, TraceMethodology FoundBy, NarrowingMethodology? FilteredOutBy = null);
