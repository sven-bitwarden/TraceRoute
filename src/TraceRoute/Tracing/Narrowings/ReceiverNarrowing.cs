namespace TraceRoute.Tracing.Narrowings;

/// <summary>Only a call on a receiver that can be the walked type counts (#8349: 108 routes through an unrelated interface's <c>Dispose</c>).</summary>
public sealed class ReceiverNarrowing : NarrowingMethodology
{
    public override string Description => "Only calls on a receiver that can be the walked type count.";

    public override IReadOnlyCollection<Type> Dependencies => [typeof(TypeParameterNarrowing)];

    public override bool ShouldRun(StepCandidate step) => !step.Settled && step.From.As is not null && !step.Caller.OnThis && step.Caller.Receiver is not null;

    public override void Run(StepCandidate step)
    {
        if (!step.CanBe(step.Caller.Receiver!))
        {
            step.Nodes = [];
        }
    }
}
