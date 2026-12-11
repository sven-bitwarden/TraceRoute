namespace TraceRoute.Sdk.Steps;

/// <summary>The item around each reference: a function, or the field or variant the reference is in.</summary>
public sealed class ReferenceStep : RustStepMethodology
{
    public override string Description => "The item around each reference to it, outside tests and use declarations.";

    public override IEnumerable<string> Run(RustStepContext context) => context.Users.Where(u => !u.InImplHeader).Select(u => u.User);
}
