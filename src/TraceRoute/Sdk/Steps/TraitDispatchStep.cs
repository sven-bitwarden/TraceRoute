namespace TraceRoute.Sdk.Steps;

/// <summary>
/// A trait impl's method runs from calls through the trait's method, when they can reach it (see
/// <see cref="RustWorkspace.Dispatches"/>). Concrete calls resolve to the impl's own method, so the trait method's
/// callers are exactly the dynamic and generic ones.
/// </summary>
public sealed class TraitDispatchStep : RustStepMethodology
{
    public override string Description => "The trait's method, for an impl's method that calls through the trait can reach.";

    public override bool ShouldRun(RustStepContext context) => context.Dispatched;

    public override IEnumerable<string> Run(RustStepContext context) => [context.TraitMethod!];
}
