using TraceRoute.Tracing;

namespace TraceRoute.Sdk;

/// <summary>
/// Finds the symbols whose code runs a symbol, in the base commit's <see cref="RustWorkspace"/>. The walk
/// (<see cref="SdkTracer"/>) asks every step for each symbol it reaches, and caches the callers per symbol.
/// </summary>
public abstract class RustStepMethodology : TraceMethodology
{
    public virtual bool ShouldRun(RustStepContext context) => true;

    public abstract IEnumerable<string> Run(RustStepContext context);
}

/// <summary>A symbol's caller, and the step that found it.</summary>
public readonly record struct RustCaller(string Symbol, RustStepMethodology FoundBy);
