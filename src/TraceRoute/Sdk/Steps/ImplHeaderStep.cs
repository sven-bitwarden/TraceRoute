namespace TraceRoute.Sdk.Steps;

/// <summary>
/// A reference in an impl's header or attributes (<c>impl From&lt;X&gt; for Y</c>, <c>#[wasm_export]</c>) is used by
/// every method of the impl.
/// </summary>
public sealed class ImplHeaderStep : RustStepMethodology
{
    public override string Description => "Every method of an impl whose header or attributes name it.";

    public override IEnumerable<string> Run(RustStepContext context) => context.Users.Where(u => u.InImplHeader).Select(u => u.User);
}
