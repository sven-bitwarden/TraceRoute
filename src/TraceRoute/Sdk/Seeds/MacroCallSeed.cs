namespace TraceRoute.Sdk.Seeds;

/// <summary>An item-level macro call (<c>register_setting_key!(pub const X ...)</c>) starts from the items it defines.</summary>
public sealed class MacroCallSeed : RustSeedMethodology
{
    public override string Description => "A changed item-level macro call starts from the items it defines.";

    public override bool ShouldRun(RustChangeContext change) => change.Item?.Item.Kind == "macro call";

    public override bool Run(RustChangeContext change, SdkTracer tracer)
    {
        var item = change.Item!;
        var defined = item.Old is { } old
            ? change.Workspace.Index.DefinitionsByPath.GetValueOrDefault(change.Path)?.Where(d => old.Contains(d.Name)).Select(d => d.Symbol).ToList() ?? []
            : [];
        if (defined.Count > 0) tracer.Trace(item.Display, change.Path, defined, this);
        else if (item.Old is null) tracer.Ignored("added: whatever uses what it defines changed too", change.Path, item.Display);
        else if (!change.Workspace.IsShipped(change.Path)) tracer.Ignored("in a crate no binding links", change.Path, item.Display);
        else tracer.Untraced("a macro invoked outside any item changed, and defines nothing the index knows", change.Path, item.Display);
        return true;
    }
}
