namespace TraceRoute.Sdk.Seeds;

/// <summary>
/// Code that compiled without a trait impl can't call it, so a new one only runs from changed code, except a
/// destructor: an added <c>Drop</c> impl runs wherever its type's values go out of scope.
/// </summary>
public sealed class DropImplSeed : RustSeedMethodology
{
    public override string Description => "An added Drop impl starts from its type.";

    public override bool ShouldRun(RustChangeContext change) => change.Item is { Old: null, Impl.Trait: "Drop" };

    public override bool Run(RustChangeContext change, SdkTracer tracer)
    {
        if (change.Workspace.TypesNamed(change.Item!.Impl!.Name).ToList() is not [_, ..] types) return false;
        tracer.Trace(change.Item.Display, change.Path, types, this);
        return true;
    }
}
