namespace TraceRoute.Sdk.Seeds;

/// <summary>The toolchain or the build configuration compiles every export.</summary>
public sealed class ToolchainSeed : RustSeedMethodology
{
    public override string Description => "A changed toolchain or build configuration reaches every export of both bindings.";

    public override bool ShouldRun(RustChangeContext change) => change.Item is null && change.Path is "rust-toolchain.toml" or ".cargo/config.toml";

    public override bool Run(RustChangeContext change, SdkTracer tracer)
    {
        tracer.WholeBinding("wasm", change.Path, "the toolchain or build configuration changed");
        tracer.WholeBinding("uniffi", change.Path, "the toolchain or build configuration changed");
        return true;
    }
}
