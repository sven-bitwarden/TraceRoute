using System.Text.RegularExpressions;
using TraceRoute.Output;
using TraceRoute.Sdk.Seeds;
using TraceRoute.Tracing;

namespace TraceRoute.Sdk;

/// <summary>An export reached from a change, with the symbols in between (export first), and the methodologies every path to it needs and any path uses.</summary>
public sealed record SdkHit(Export Export, string Change, IReadOnlyList<string> Chain, Rules Needs, Rules Uses);

/// <summary>A binary's <c>main</c> reached from a change: not an export, but code something runs.</summary>
public sealed record SdkEntry(string Name, string Kind, string Change, Rules Needs, Rules Uses);

/// <param name="Hosts">Bindings whose every export is affected ("wasm", "uniffi").</param>
public sealed record SdkReport(IReadOnlyList<SdkHit> Hits, IReadOnlyList<SdkEntry> Entries, IReadOnlyList<string> Hosts, IReadOnlyList<Remark> Untraced, IReadOnlyList<Remark> Ignored);

/// <summary>
/// Walks from changed Rust items, or from API operations, up the callers in a <see cref="RustWorkspace"/> to the
/// exports. The workspace is the base commit's: Rust only compiles if whatever named a removed or renamed item changed
/// too, so callers of the head's new code are changes themselves, and everything else's callers are as they were.
/// Seeds (<see cref="RustSeedMethodology"/>) say where a change starts; steps (<see cref="RustStepMethodology"/>) find
/// each symbol's callers. <paramref name="without"/> switches methodologies off: a seed left out leaves the change to
/// the next, a step's callers are dropped.
/// </summary>
public sealed class SdkTracer(RustWorkspace workspace, Rules without = default)
{
    readonly List<SdkHit> hits = [];
    readonly List<SdkEntry> entries = [];
    readonly List<Remark> untraced = [];
    readonly List<Remark> ignored = [];
    readonly HashSet<string> hosts = [];
    readonly Dictionary<string, List<RustCaller>> callers = new(StringComparer.Ordinal);

    public MethodologyTimings Timings { get; } = new();

    public SdkReport Report() => new(hits, entries, [.. hosts.Order()], untraced, ignored);

    public void WholeBinding(string binding, string file, string reason)
    {
        hosts.Add(binding);
        ignored.Add(new Remark($"{reason}: every {binding} export", file));
    }

    public void Untraced(string reason, string? file = null, string? member = null) => untraced.Add(new Remark(reason, file, member));

    public void Ignored(string reason, string? file = null, string? member = null) => ignored.Add(new Remark(reason, file, member));

    /// <summary>Runs the seeds on a change, the first that decides it tracing it. False when none does.</summary>
    public bool Seed(RustChangeContext change)
    {
        foreach (var seed in Methodologies.RustSeeds.Where(s => !without.Has(s) && s.ShouldRun(change)))
        {
            var decided = false;
            Timings.Time(seed, () => (decided = seed.Run(change, this)) ? 1 : 0);
            if (decided) return true;
        }
        return false;
    }

    /// <summary>Traces a changed Rust file: each changed item (a changed export is itself), then its imports.</summary>
    public void TraceRust(RustChangeContext file)
    {
        var headExports = (file.Head?.Exports() ?? []).ToLookup(e => e.Item, e => e.Export);
        var changedItem = Methodologies.Get<ChangedItemSeed>();
        foreach (var change in RustDiff.Compare(file.Path, file.OldItems, file.Head?.Items ?? []))
        {
            foreach (var export in change.New is { } now && !without.Has(changedItem) ? headExports[now] : [])
            {
                hits.Add(new SdkHit(export, change.Display, [export.Name], new Rules().With(changedItem), new Rules().With(changedItem)));
            }
            if (change.Item.Kind == "use" || Seed(file with { Item = change })) continue; // imports: ImportsSeed, below
            if (change.Old is null) Ignored("added: whatever calls it changed too", change.Path, change.Display);
            else if (!workspace.IsShipped(change.Path)) Ignored("in a crate no binding links", change.Path, change.Display);
            else Untraced("not in rust-analyzer's index (compiled out, or not part of a crate)", change.Path, change.Display);
        }
        Seed(file);
    }

    /// <summary>
    /// Walks from <paramref name="starts"/> to every export above them, recording dead ends. <paramref name="seed"/> is
    /// how the change got there; null for a route's API operations.
    /// </summary>
    public void Trace(string change, string? file, IReadOnlyCollection<string> starts, RustSeedMethodology? seed)
    {
        // Symbols are numbered as they're reached (the starts first): the rules' fixpoint runs over arrays, not strings.
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        var order = new List<string>();
        var parent = new List<int>();
        var steps = new List<List<(int From, RustStepMethodology By)>>();
        foreach (var start in starts) Reach(start, -1);
        var startCount = order.Count;
        var deadEnds = new List<string>();
        var reached = new List<(int Node, Export? Export, string? Binary)>();
        for (var node = 0; node < order.Count; node++)
        {
            var symbol = order[node];
            var exports = workspace.Exports.GetValueOrDefault(symbol);
            reached.AddRange((exports ?? []).Select(e => (node, (Export?)e, (string?)null)));
            var callers = Callers(symbol);
            if (callers.Count == 0 && exports is null)
            {
                if (Binary(symbol) is { } kind) reached.Add((node, null, kind));
                else deadEnds.Add(Display(symbol));
            }
            foreach (var caller in callers) steps[Reach(caller.Symbol, node)].Add((node, caller.FoundBy));
        }
        var (needs, uses) = RulesOf(startCount, seed is null ? default : new Rules().With(seed), steps);
        foreach (var (node, export, binary) in reached)
        {
            if (export is not null) hits.Add(new SdkHit(export, change, Chain(node, order, parent), needs[node], uses[node]));
            else entries.Add(new SdkEntry(Display(order[node]), binary!, change, needs[node], uses[node]));
        }
        if (reached.Count == 0) ignored.Add(new Remark("reaches no export: nothing outside tests uses what it reaches", file, change, deadEnds.Count > 0 ? deadEnds : null));

        int Reach(string symbol, int from)
        {
            if (index.TryGetValue(symbol, out var node)) return node;
            index[symbol] = node = order.Count;
            order.Add(symbol);
            parent.Add(from);
            steps.Add([]);
            return node;
        }
    }

    /// <summary>The symbols whose code runs <paramref name="symbol"/>, by the steps not switched off.</summary>
    IReadOnlyList<RustCaller> Callers(string symbol)
    {
        if (!callers.TryGetValue(symbol, out var all))
        {
            var context = new RustStepContext(workspace, symbol);
            var found = new List<RustCaller>();
            foreach (var step in Methodologies.RustSteps.Where(s => s.ShouldRun(context)))
            {
                Timings.Time(step, () =>
                {
                    var count = found.Count;
                    found.AddRange(step.Run(context).Select(s => new RustCaller(s, step)));
                    return found.Count - count;
                });
            }
            callers[symbol] = all = [.. found.Distinct()];
        }
        return without.Bits == 0 ? all : [.. all.Where(c => !without.Has(c.FoundBy))];
    }

    /// <summary>
    /// For each node the walk reached, the methodologies every path to it from the starts takes, and those any path
    /// takes: a fixpoint over the steps, since calls can be recursive.
    /// </summary>
    static (Rules[] Needs, Rules[] Uses) RulesOf(int startCount, Rules seed, List<List<(int From, RustStepMethodology By)>> steps)
    {
        var needs = new Rules[steps.Count];
        var uses = new Rules[steps.Count];
        for (var node = 0; node < steps.Count; node++) (needs[node], uses[node]) = node < startCount ? (seed, seed) : (Rules.All, default);
        for (var changed = true; changed;)
        {
            changed = false;
            for (var node = startCount; node < steps.Count; node++)
            {
                var (need, use) = (Rules.All, default(Rules));
                foreach (var (from, step) in steps[node])
                {
                    need = need.And(needs[from].With(step));
                    use = use.Or(uses[from].With(step));
                }
                changed |= need != needs[node] || use != uses[node];
                (needs[node], uses[node]) = (need, use);
            }
        }
        return (needs, uses);
    }

    static List<string> Chain(int node, List<string> order, List<int> parent)
    {
        var chain = new List<string>();
        for (var n = node; n >= 0 && chain.Count < 64; n = parent[n]) chain.Add(Display(order[n]));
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
