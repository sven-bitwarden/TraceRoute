namespace TraceRoute.Sdk.Seeds;

/// <summary>
/// An added method of an impl of a trait the base holds as <c>dyn</c> (<c>UnlockHandler</c>): changed code registers
/// it, and it runs from the base's calls through the trait (#1718).
/// </summary>
public sealed class DynTraitImplSeed : RustSeedMethodology
{
    public override string Description => "An added method of an impl of a trait held as dyn starts from the trait's method.";

    public override bool ShouldRun(RustChangeContext change) => change.Item is { Old: null, Impl.Trait: not null, Item.Kind: "fn" };

    public override bool Run(RustChangeContext change, SdkTracer tracer)
    {
        if (change.Workspace.DynTraitMethods(change.Item!.Impl!.Trait!, change.Item.Item.Name).ToList() is not [_, ..] methods) return false;
        tracer.Trace(change.Item.Display, change.Path, methods, this);
        return true;
    }
}
