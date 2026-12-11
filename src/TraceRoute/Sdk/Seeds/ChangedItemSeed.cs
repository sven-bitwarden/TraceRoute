namespace TraceRoute.Sdk.Seeds;

/// <summary>
/// A changed or removed item starts from its symbol in the base. Only the base is indexed: Rust only compiles if
/// whatever named a removed or renamed item changed too, so the head's new code is only called by changes. A changed
/// export is also reported as itself (see <see cref="SdkTracer.TraceRust"/>).
/// </summary>
public sealed class ChangedItemSeed : RustSeedMethodology
{
    public override string Description => "A changed or removed item starts from its symbol in the base; a changed export is itself.";

    public override bool ShouldRun(RustChangeContext change) => change.Item?.Old is not null;

    public override bool Run(RustChangeContext change, SdkTracer tracer)
    {
        if (change.Base?.Symbol(change.Item!.Old!) is not { } symbol) return false;
        tracer.Trace(change.Item.Display, change.Path, [symbol], this);
        return true;
    }
}
