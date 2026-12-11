namespace TraceRoute.Sdk.Steps;

/// <summary>
/// A trait impl's method that calls through the trait don't reach runs wherever its type is used: <c>?</c>'s
/// <c>From</c>, <c>.try_into()</c>, <c>Display</c> and generic helpers like <c>KeyStore::decrypt&lt;T: Decryptable&gt;</c>
/// name no impl. Only for the workspace's types.
/// </summary>
public sealed class SelfTypeStep : RustStepMethodology
{
    public override string Description => "Its self type, for a trait impl's method that calls through the trait can't reach.";

    public override bool ShouldRun(RustStepContext context) => context.TraitImpl is ({ } self, _) && !context.Dispatched && context.Workspace.Index.Definitions.ContainsKey(self);

    public override IEnumerable<string> Run(RustStepContext context) => [context.TraitImpl!.Value.Self!];
}
