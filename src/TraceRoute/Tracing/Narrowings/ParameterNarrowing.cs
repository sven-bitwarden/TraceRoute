using Microsoft.CodeAnalysis;
using TraceRoute.Analysis;

namespace TraceRoute.Tracing.Narrowings;

/// <summary>
/// A call on one of the caller's own parameters (<c>query.Run()</c> in <c>GetCountFromQuery&lt;T&gt;(IQuery&lt;T&gt; query)</c>)
/// is decided by what its callers pass: only call sites whose argument can be the walked type count, and one that
/// passes on its own parameter carries that up a level. Unknown arguments (omitted, <c>null</c>) and callers that
/// don't call by name keep counting (#8422: a changed EF query reached all 8 callers of <c>GetCountFromQuery</c>).
/// </summary>
public sealed class ParameterNarrowing : NarrowingMethodology
{
    public override string Description => "A call on a parameter only reaches callers that can pass the walked type.";

    public override bool ShouldRun(StepCandidate step) =>
        !step.Settled && step.From.As is not null && !step.Caller.OnThis
        && step.Caller.Parameter is { ContainingSymbol: IMethodSymbol method }
        && SymbolIdentity.Instance.Equals(method.OriginalDefinition, step.Caller.Symbol.OriginalDefinition);

    public override void Run(StepCandidate step) =>
        step.Nodes = [.. step.Nodes.Select(n => n with { Passed = new Passing(step.Caller.Parameter!.Ordinal, step.From.As!) })];

    public override async Task<List<Step>> FilterAsync(PreparedNode from, List<Step> steps, CallerGraph graph, CancellationToken ct)
    {
        if (from.Node.Passed is not { } passed)
        {
            return steps;
        }
        var arguments = await graph.ArgumentsAsync(from.Node.Symbol, passed.Ordinal, ct);
        var kept = new List<Step>();
        foreach (var step in steps)
        {
            var caller = step.Node;
            var sites = arguments.Where(a => SymbolIdentity.Instance.Equals(a.Caller.OriginalDefinition, caller.Symbol.OriginalDefinition)).ToList();
            var possible = sites.Where(a => a.Type is null || Symbols.CanBeBoth(a.Type, passed.Type)).ToList();
            if (sites.Count > 0 && possible.Count == 0)
            {
                if (from.KeepFilteredOut)
                {
                    kept.Add(step with { Node = caller with { Passed = null }, FilteredOutBy = step.FilteredOutBy ?? this });
                }
                continue;
            }
            var passedOn = possible.Select(a => a.PassedOn).ToList();
            kept.Add(possible.Count > 0 && passedOn.All(p => p is { ContainingSymbol: IMethodSymbol method }
                    && SymbolIdentity.Instance.Equals(method.OriginalDefinition, caller.Symbol.OriginalDefinition)
                    && p.Ordinal == passedOn[0]!.Ordinal)
                ? step with { Node = caller with { Passed = passed with { Ordinal = passedOn[0]!.Ordinal } } }
                : step);
        }
        return kept;
    }
}
