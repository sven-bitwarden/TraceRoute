using System.Text.RegularExpressions;

namespace TraceRoute.Sdk.Seeds;

/// <summary>
/// A file in a binding crate (<c>bitwarden-wasm-internal</c>, <c>bitwarden-uniffi</c>) that isn't Rust packages that
/// binding. Its Rust is traced like any other.
/// </summary>
public sealed partial class BindingPackagingSeed : RustSeedMethodology
{
    public override string Description => "A changed file packaging a binding crate reaches every export of that binding.";

    public override bool ShouldRun(RustChangeContext change) => change.Item is null && !change.Path.EndsWith(".rs", StringComparison.Ordinal) && BindingCrate().IsMatch(change.Path);

    public override bool Run(RustChangeContext change, SdkTracer tracer)
    {
        tracer.WholeBinding(BindingCrate().Match(change.Path).Groups[1].Value, change.Path, "the binding crate's packaging changed");
        return true;
    }

    [GeneratedRegex(@"^crates/bitwarden-(wasm|uniffi)")]
    private static partial Regex BindingCrate();
}
