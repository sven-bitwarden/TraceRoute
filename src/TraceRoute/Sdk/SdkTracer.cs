using System.Text.RegularExpressions;
using TraceRoute.Output;

namespace TraceRoute.Sdk;

/// <summary>An export reached from a change, with the symbols in between (export first).</summary>
public sealed record SdkHit(Export Export, string Change, IReadOnlyList<string> Chain);

/// <summary>A binary's <c>main</c> reached from a change: not an export, but code something runs.</summary>
public sealed record SdkEntry(string Name, string Kind, string Change);

/// <param name="Hosts">Bindings whose every export is affected ("wasm", "uniffi").</param>
public sealed record SdkReport(IReadOnlyList<SdkHit> Hits, IReadOnlyList<SdkEntry> Entries, IReadOnlyList<string> Hosts, IReadOnlyList<Remark> Untraced, IReadOnlyList<Remark> Ignored);

/// <summary>
/// Walks from changed Rust items, or from API operations, up the callers in a <see cref="RustWorkspace"/> to the
/// exports. The workspace is the base commit's: Rust only compiles if whatever named a removed or renamed item changed
/// too, so callers of the head's new code are changes themselves, and everything else's callers are as they were.
/// </summary>
public sealed class SdkTracer(RustWorkspace workspace)
{
    readonly List<SdkHit> hits = [];
    readonly List<SdkEntry> entries = [];
    readonly List<Remark> untraced = [];
    readonly List<Remark> ignored = [];
    readonly HashSet<string> hosts = [];

    public SdkReport Report() => new(hits, entries, [.. hosts.Order()], untraced, ignored);

    public void WholeBinding(string binding, string file, string reason)
    {
        hosts.Add(binding);
        ignored.Add(new Remark($"{reason}: every {binding} export", file));
    }

    public void Untraced(string reason, string? file = null, string? member = null) => untraced.Add(new Remark(reason, file, member));

    public void Ignored(string reason, string? file = null, string? member = null) => ignored.Add(new Remark(reason, file, member));

    /// <summary>Traces one file's changed items. <paramref name="head"/> is the file's head version, null when deleted.</summary>
    public void TraceChanges(IReadOnlyList<RustChange> changes, RustFile? head)
    {
        var @base = changes.Count > 0 && workspace.Files.TryGetValue(changes[0].Path, out var file) ? file : null;
        var headExports = head?.Exports().ToDictionary(e => e.Item, e => e.Export) ?? [];
        foreach (var change in changes)
        {
            if (change.New is { } now && headExports.TryGetValue(now, out var export))
            {
                hits.Add(new SdkHit(export, change.Display, [export.Name]));
            }
            if (change.Item.Kind == "use") continue; // see TraceImports
            if (change.Item.Kind == "macro call")
            {
                TraceMacroCall(change);
                continue;
            }
            var symbol = change.Old is { } old ? @base?.Symbol(old) : null;
            if (symbol is not null)
            {
                Trace(change.Display, change.Path, [symbol]);
            }
            else if (change.Old is null && change.Impl?.Trait == "Drop" && workspace.TypesNamed(change.Impl.Name).ToList() is [_, ..] types)
            {
                // Code that compiled without a trait impl can't call it, so a new one only runs from changed code, except a
                // destructor: that runs wherever the type's values go out of scope.
                Trace(change.Display, change.Path, types);
            }
            else if (change.Old is null && change.Impl?.Trait is { } trait && change.Item.Kind == "fn"
                && workspace.DynTraitMethods(trait, change.Item.Name).ToList() is [_, ..] methods)
            {
                // Nor a new impl of a trait held as dyn: changed code registers it, and it runs wherever code calls through it.
                Trace(change.Display, change.Path, methods);
            }
            else if (change.Old is null)
            {
                Ignored("added: whatever calls it changed too", change.Path, change.Display);
            }
            else if (!workspace.IsShipped(change.Path))
            {
                Ignored("in a crate no binding links", change.Path, change.Display);
            }
            else
            {
                Untraced("not in rust-analyzer's index (compiled out, or not part of a crate)", change.Path, change.Display);
            }
        }
    }

    /// <summary>An item-level macro call (<c>register_setting_key!(pub const X ...)</c>) is traced from the items it defines.</summary>
    void TraceMacroCall(RustChange change)
    {
        var defined = change.Old is { } old
            ? workspace.Index.DefinitionsByPath.GetValueOrDefault(change.Path)?.Where(d => old.Contains(d.Name)).Select(d => d.Symbol).ToList() ?? []
            : [];
        if (defined.Count > 0) Trace(change.Display, change.Path, defined);
        else if (change.Old is null) Ignored("added: whatever uses what it defines changed too", change.Path, change.Display);
        else if (!workspace.IsShipped(change.Path)) Ignored("in a crate no binding links", change.Path, change.Display);
        else Untraced("a macro invoked outside any item changed, and defines nothing the index knows", change.Path, change.Display);
    }

    /// <summary>
    /// Imports: a name imported from a different path on each side binds to something else, so the file's items that
    /// use it are traced. Added and removed names only matter to code that changed to use or stop using them.
    /// </summary>
    public void TraceImports(string path, IReadOnlyList<RustItem> old, IReadOnlyList<RustItem> @new)
    {
        if (!workspace.Files.TryGetValue(path, out var @base)) return;
        var (before, after) = (RustDiff.Imports(old.SelectMany(i => i.Descendants().Prepend(i))), RustDiff.Imports(@new.SelectMany(i => i.Descendants().Prepend(i))));
        var rebound = before.Where(b => after.TryGetValue(b.Key, out var now) && now != b.Value).Select(b => b.Key).ToHashSet();
        if (rebound.Count == 0) return;
        var users = @base.Items.SelectMany(i => i.Descendants().Prepend(i))
            .Where(i => i is { Kind: not ("use" or "impl" or "mod" or "trait"), IsTest: false } && i.Text.Split(' ').Any(rebound.Contains))
            .Select(@base.Symbol).OfType<string>().ToList();
        if (users.Count > 0) Trace($"imports of {string.Join(", ", rebound.Order())}", path, users);
    }

    /// <summary>Walks from <paramref name="starts"/> to every export above them, recording dead ends.</summary>
    public void Trace(string change, string? file, IReadOnlyCollection<string> starts)
    {
        var parent = new Dictionary<string, string?>(StringComparer.Ordinal);
        var queue = new Queue<string>(starts.Where(s => parent.TryAdd(s, null)));
        var deadEnds = new List<string>();
        var reached = false;
        while (queue.TryDequeue(out var symbol))
        {
            if (workspace.Exports.TryGetValue(symbol, out var export))
            {
                hits.Add(new SdkHit(export, change, Chain(symbol, parent)));
                reached = true;
            }
            var callers = workspace.Callers(symbol);
            if (callers.Count == 0 && export is null)
            {
                if (Binary(symbol) is { } kind)
                {
                    entries.Add(new SdkEntry(Display(symbol), kind, change));
                    reached = true;
                }
                else
                {
                    deadEnds.Add(Display(symbol));
                }
            }
            foreach (var caller in callers)
            {
                if (parent.TryAdd(caller, symbol)) queue.Enqueue(caller);
            }
        }
        if (!reached) ignored.Add(new Remark("reaches no export: nothing outside tests uses what it reaches", file, change, deadEnds.Count > 0 ? deadEnds : null));
    }

    static List<string> Chain(string symbol, Dictionary<string, string?> parent)
    {
        var chain = new List<string>();
        for (string? s = symbol; s is not null && chain.Count < 64; s = parent[s]) chain.Add(Display(s));
        return chain;
    }

    /// <summary>A binary's entry: <c>main</c> in <c>src/main.rs</c> or <c>src/bin/</c> ("bin"), or in <c>build.rs</c>.</summary>
    string? Binary(string symbol)
    {
        if (Scip.Name(symbol) != "main" || workspace.Index.Definitions.GetValueOrDefault(symbol) is not [var definition, ..]) return null;
        return definition.Path.EndsWith("build.rs", StringComparison.Ordinal) ? "build script"
            : Regex.IsMatch(definition.Path, @"src/(main\.rs|bin/)") ? "bin" : null;
    }

    /// <summary><c>bitwarden-vault folder/create/impl#[FoldersClient]create().</c> as <c>FoldersClient::create</c>.</summary>
    public static string Display(string symbol)
    {
        var descriptors = Scip.Descriptors(symbol);
        var impl = Regex.Match(descriptors, @"impl#\[([^\]]+)\](?:\[[^\]]*\])?([^/]*)$");
        var name = impl.Success ? $"{impl.Groups[1].Value}#{impl.Groups[2].Value}" : descriptors[(descriptors.TrimEnd('/', '#', '.').LastIndexOf('/') + 1)..];
        name = name.Replace("().", "").TrimEnd('#', '.', '!', '/').Replace("#", "::");
        return name == "main" ? $"{Scip.Crate(symbol)}::main" : name;
    }
}
