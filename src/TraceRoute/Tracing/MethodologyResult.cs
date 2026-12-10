namespace TraceRoute.Tracing;

/// <summary>What one run of a methodology found. Methodologies with more to tell subclass it.</summary>
public class MethodologyResult(IReadOnlyCollection<TraceResult> results)
{
    public IReadOnlyCollection<TraceResult> Results => results;
}
