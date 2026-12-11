namespace TraceRoute.Sdk;

/// <summary>A symbol the walk reached, with what the steps that find its callers share.</summary>
public sealed class RustStepContext(RustWorkspace workspace, string symbol)
{
    public RustWorkspace Workspace => workspace;
    public string Symbol => symbol;

    /// <summary>The items whose code references the symbol, outside tests and <c>use</c> (see <see cref="RustWorkspace.Users"/>).</summary>
    public IReadOnlyList<(string User, bool InImplHeader)> Users => field ??=
        [.. (workspace.Index.References.GetValueOrDefault(symbol) ?? []).SelectMany(r => workspace.Users(r, symbol, null))];

    /// <summary>For a method in <c>impl Trait for Type</c>: the type's and the trait's symbols.</summary>
    public (string? Self, string? Trait)? TraitImpl { get; } = workspace.TraitImpl(symbol);

    /// <summary>For a method of an impl of one of the workspace's traits: the trait's method it implements.</summary>
    public string? TraitMethod => TraitImpl is (_, { } trait) && workspace.Index.Definitions.ContainsKey(trait) ? $"{trait}{Scip.Name(symbol)}()." : null;

    /// <summary>Whether a call through the trait's method can run this one (see <see cref="RustWorkspace.Dispatches"/>).</summary>
    public bool Dispatched => TraitMethod is not null && workspace.Dispatches(TraitImpl!.Value.Trait!);
}
