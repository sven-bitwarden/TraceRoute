namespace TraceRoute.Sdk.Steps;

/// <summary>
/// Calls to the trait's method from blanket impls over the trait (<c>impl&lt;H: RpcHandler&gt; ErasedRpcHandler for H</c>),
/// which erase the type behind another trait: held as <c>dyn</c>, so a handler runs from <c>JsIpcClient.start</c>.
/// Other generic code isn't followed: it's called with other types too.
/// </summary>
public sealed class BlanketAdapterStep : RustStepMethodology
{
    public override string Description => "Calls from blanket impls over the trait, for a trait impl's method that calls through the trait can't reach.";

    public override bool ShouldRun(RustStepContext context) => context.TraitMethod is not null && !context.Dispatched;

    public override IEnumerable<string> Run(RustStepContext context)
    {
        var (method, bound) = (context.TraitMethod!, Scip.Name(context.TraitImpl!.Value.Trait!));
        return (context.Workspace.Index.References.GetValueOrDefault(method) ?? []).SelectMany(r => context.Workspace.Users(r, method, bound)).Select(u => u.User);
    }
}
