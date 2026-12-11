using Microsoft.CodeAnalysis;

namespace TraceRoute.Tracing;

/// <summary>A member a change starts the walk from.</summary>
public sealed record Start(TraceMethodology FoundBy, ISymbol Member) : TraceResult(FoundBy);

/// <summary>
/// Decides where a change starts: the changed member itself, or what a change to a registration, a SQL object or a
/// project file affects. The first seed, in the order <see cref="Methodologies"/> lists them, that decides a change wins.
/// </summary>
public abstract class SeedMethodology : TraceMethodology
{
    public virtual bool ShouldRun(ChangeContext change) => true;

    /// <summary>Null leaves the change to the next seed.</summary>
    public abstract Task<SeedResult?> RunAsync(ChangeContext change, CancellationToken ct);

    /// <summary>The walk starts from <paramref name="members"/>; none is a change outside any member.</summary>
    protected SeedResult Starts(IEnumerable<ISymbol> members) =>
        members.Select(m => new Start(this, m)).ToList() is { Count: > 0 } starts ? new(starts) : NotTraced("not traced: not inside a member");

    protected static SeedResult Ignored(string reason) => new([], ignored: reason);

    protected static SeedResult NotTraced(string reason) => new([], notTraced: reason);
}
