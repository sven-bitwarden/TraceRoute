using TraceRoute.Analysis;

namespace TraceRoute.Tracing.Narrowings;

/// <summary>
/// A call on <c>this</c> runs on the same object: walking up from an override <c>S.M</c> through a call on <c>this</c>
/// in a base type keeps <c>S</c>, and only calls on receivers that can be an <c>S</c> count after it (#9022).
/// </summary>
public sealed class ThisNarrowing : NarrowingMethodology
{
    public override string Description => "A call on this keeps the type the walk runs as.";

    public override bool ShouldRun(StepCandidate step) => step.Caller.OnThis;

    public override void Run(StepCandidate step)
    {
        var caller = step.Caller.Symbol;
        if (step.From.As is not { } walked)
        {
            step.Settle([new(caller, caller.ContainingType)]);
            return;
        }
        if (caller.ContainingType is { } type && step.CanBe(type))
        {
            step.Settle([new(caller, Symbols.IsBase(type, walked) ? walked : type)]);
            return;
        }
        step.Settle([new(caller, null)]); // as the walk would without this narrowing
        step.FilterOut(this, caller.ContainingType);
    }
}
