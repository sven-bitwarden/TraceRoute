namespace TraceRoute.Sdk.Seeds;

/// <summary>A crate's <c>uniffi.toml</c> configures how its every item is bound.</summary>
public sealed class UniffiConfigSeed : RustSeedMethodology
{
    public override string Description => "A changed uniffi.toml starts from every item of its crate.";

    public override bool ShouldRun(RustChangeContext change) => change.Item is null && change.Path.EndsWith("uniffi.toml", StringComparison.Ordinal);

    public override bool Run(RustChangeContext change, SdkTracer tracer)
    {
        tracer.Trace(change.Path, change.Path, Cargo.CrateSymbols(change.Workspace, System.IO.Path.GetDirectoryName(change.Path)!), this);
        return true;
    }
}
