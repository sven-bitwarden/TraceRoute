namespace TraceRoute.Tracing.Seeds;

/// <summary>A seed for a changed C# member, as opposed to a whole file.</summary>
public abstract class MemberSeed : SeedMethodology
{
    public sealed override bool ShouldRun(ChangeContext change) => change.Node is not null && Applies(change);

    protected virtual bool Applies(ChangeContext change) => true;
}
