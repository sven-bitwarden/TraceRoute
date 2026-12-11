namespace TraceRoute.Sdk.Seeds;

/// <summary>A changed manifest or lock file reaches the crates whose dependencies it changes (see <see cref="Sdk.Cargo"/>).</summary>
public sealed class CargoSeed : RustSeedMethodology
{
    public override string Description => "A changed dependency in a manifest or the lock file starts from every item of the crates using it.";

    public override bool ShouldRun(RustChangeContext change) => change.Item is null && System.IO.Path.GetFileName(change.Path) is "Cargo.toml" or "Cargo.lock";

    public override bool Run(RustChangeContext change, SdkTracer tracer)
    {
        var manifests = change.Workspace.Sources.Where(s => s.Key.EndsWith("Cargo.toml", StringComparison.Ordinal) || s.Key == "Cargo.lock").ToDictionary();
        Cargo.Trace(change.Path, change.Old, change.New, manifests, change.Workspace, tracer, this);
        return true;
    }
}
