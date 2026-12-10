using Microsoft.CodeAnalysis;

namespace TraceRoute.Tracing;

/// <summary>Where a change starts, or why it doesn't: it's ignored (it can't affect production), or it can't be traced.</summary>
public sealed class SeedResult(IReadOnlyCollection<Start> starts, string? ignored = null, string? notTraced = null) : MethodologyResult(starts)
{
    public IEnumerable<ISymbol> Starts => starts.Select(s => s.Member);

    public string? Ignored => ignored;

    public string? NotTraced => notTraced;
}
