namespace TraceRoute.Sdk.Steps;

/// <summary>
/// A variant's enum, and the type of a field that serialization or the FFI reads: data read without code naming the
/// field. A service struct's private <c>Arc&lt;dyn Repository&gt;</c> field doesn't make every user of the service a
/// caller of the repository.
/// </summary>
public sealed class ContainerStep : RustStepMethodology
{
    public override string Description => "A variant's enum, and the type of a field that serialization or the FFI reads.";

    public override IEnumerable<string> Run(RustStepContext context) =>
        Scip.Parent(context.Symbol) is { } parent && (Scip.Descriptors(context.Symbol).EndsWith('#') || context.Workspace.IsData(parent)) ? [parent] : [];
}
