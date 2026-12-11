using TraceRoute.Tracing;

namespace TraceRoute.Sdk;

/// <summary>
/// Decides where an SDK change starts: a changed Rust item's symbol, what a macro call defines, the crates a manifest
/// change reaches. It traces the change on the <see cref="SdkTracer"/> it's given. The first seed, in the order
/// <see cref="Methodologies"/> lists them, that decides a change wins.
/// </summary>
public abstract class RustSeedMethodology : TraceMethodology
{
    public abstract bool ShouldRun(RustChangeContext change);

    /// <summary>Traces the change, or returns false to leave it to the next seed.</summary>
    public abstract bool Run(RustChangeContext change, SdkTracer tracer);
}
