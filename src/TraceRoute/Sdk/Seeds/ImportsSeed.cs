namespace TraceRoute.Sdk.Seeds;

/// <summary>
/// A name imported from a different path on each side binds to something else, so the file's items that use it start.
/// Added and removed names only matter to code that changed to use or stop using them (tracing every user of every
/// name in a changed <c>use</c> group made #1721 reach every client).
/// </summary>
public sealed class ImportsSeed : RustSeedMethodology
{
    public override string Description => "A name imported from somewhere else starts from the file's items that use it.";

    public override bool ShouldRun(RustChangeContext change) => change.Item is null && change.Path.EndsWith(".rs", StringComparison.Ordinal);

    public override bool Run(RustChangeContext change, SdkTracer tracer)
    {
        if (change.Base is not { } @base) return false;
        var (before, after) = (RustDiff.Imports(change.OldItems.SelectMany(i => i.Descendants().Prepend(i))), RustDiff.Imports((change.Head?.Items ?? []).SelectMany(i => i.Descendants().Prepend(i))));
        var rebound = before.Where(b => after.TryGetValue(b.Key, out var now) && now != b.Value).Select(b => b.Key).ToHashSet();
        if (rebound.Count == 0) return false;
        var users = @base.Items.SelectMany(i => i.Descendants().Prepend(i))
            .Where(i => i is { Kind: not ("use" or "impl" or "mod" or "trait"), IsTest: false } && i.Text.Split(' ').Any(rebound.Contains))
            .Select(@base.Symbol).OfType<string>().ToList();
        if (users.Count == 0) return false;
        tracer.Trace($"imports of {string.Join(", ", rebound.Order())}", change.Path, users, this);
        return true;
    }
}
