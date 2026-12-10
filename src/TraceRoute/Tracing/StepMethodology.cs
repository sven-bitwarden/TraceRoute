using Microsoft.CodeAnalysis;
using TraceRoute.Analysis;

namespace TraceRoute.Tracing;

/// <summary>A member whose code runs the member a step walks from, and what the call is made on.</summary>
/// <param name="Receiver">The static type of the object the member is called on; null when it's unknown, static or <c>this</c>.</param>
/// <param name="OnThis">Called on <c>this</c> (or <c>base</c>), so the caller runs on the same object.</param>
/// <param name="Parameter">Called on one of the caller's own parameters, so the caller's callers decide what it is.</param>
public sealed record Caller(TraceMethodology FoundBy, ISymbol Symbol, ITypeSymbol? Receiver = null, bool OnThis = false, IParameterSymbol? Parameter = null)
    : TraceResult(FoundBy);

/// <summary>
/// Finds callers of a member: code that runs it. The walk asks every step methodology, in tiers of their dependencies,
/// for each member it reaches (see <see cref="CallerGraph"/>), and caches the callers per member.
/// </summary>
public abstract class StepMethodology : TraceMethodology
{
    public virtual bool ShouldRun(StepContext context) => true;

    public abstract Task<MethodologyResult> RunAsync(StepContext context, CancellationToken ct);

    protected MethodologyResult Found(IEnumerable<ISymbol> callers, bool onThis = false) => new([.. callers.Select(c => new Caller(this, c, OnThis: onThis))]);
}
