using System.Text.RegularExpressions;

namespace TraceRoute.Sdk;

/// <summary>A function the SDK exports to the clients: <c>FoldersClient.create</c> through <c>wasm</c> or <c>uniffi</c>.</summary>
public sealed record Export(string Binding, string Name)
{
    public override string ToString() => $"{Name}  [{Binding}]";
}

/// <summary>A parsed Rust file, with its items' SCIP symbols when it's in the index.</summary>
public sealed class RustFile(string path, string text, ScipIndex? index)
{
    public string Path => path;
    public string Text => text;
    public IReadOnlyList<RustItem> Items { get; } = RustSource.Parse(text);
    public string[] Lines => field ??= text.Split('\n');

    /// <summary>Test code by location: a tests/, benches/ or examples/ folder.</summary>
    public bool IsTestFile { get; } = Regex.IsMatch(path, @"(^|/)(tests|benches|examples)/");

    /// <summary>The items containing <paramref name="pos"/>, outermost first.</summary>
    public List<RustItem> Chain(Pos pos)
    {
        var chain = new List<RustItem>();
        for (var items = Items; items.FirstOrDefault(i => i.Contains(pos)) is { } item; items = item.Children) chain.Add(item);
        return chain;
    }

    /// <summary>The item's symbol: the index's definition on its name's line with its name.</summary>
    public string? Symbol(RustItem item)
    {
        var suffix = item.Kind switch { "fn" => "().", "macro" => "!", "const" or "static" => ".", "mod" => "/", _ => "#" };
        var symbol = index?.DefinitionsByPath.GetValueOrDefault(path)?
            .FirstOrDefault(d => d.Name.Line == item.NamePos.Line && d.Symbol.EndsWith(suffix, StringComparison.Ordinal) && Scip.Name(d.Symbol) == item.Name)?.Symbol;
        if (symbol is not null || item.Kind != "fn" || index is null) return symbol;
        // A trait method under #[automock] has no definition of its own (the mock's claims its name), only references.
        var chain = Chain(item.NamePos);
        return chain.Count > 1 && chain[^2].Kind == "trait" && Symbol(chain[^2]) is { } trait && index.References.ContainsKey($"{trait}{item.Name}().")
            ? $"{trait}{item.Name}()."
            : null;
    }

    /// <summary>The symbol referenced at a position, such as an impl's trait or self type.</summary>
    public string? ReferenceAt(Pos pos) => index?.ReferencesByPath.GetValueOrDefault(path)?.FirstOrDefault(r => r.Pos.Line == pos.Line && r.Pos.Column == pos.Column).Symbol;

    /// <summary>The functions the file exports, with the items they are, outside tests.</summary>
    public IEnumerable<(RustItem Item, Export Export)> Exports() => ExportsIn(Items);

    static IEnumerable<(RustItem, Export)> ExportsIn(IReadOnlyList<RustItem> items)
    {
        foreach (var item in items.Where(i => !i.IsTest))
        {
            var binding = Binding(item.Attributes);
            if (item.Kind == "impl" && item.Trait is null && binding is not null)
            {
                foreach (var method in item.Children.Where(c => c is { Kind: "fn", IsPublic: true, IsTest: false }))
                {
                    yield return (method, new Export(binding, $"{item.Name}.{method.Name}"));
                }
            }
            else if (item is { Kind: "fn", IsPublic: true } && binding is not null)
            {
                yield return (item, new Export(binding, item.Name));
            }
            else if (item.Kind == "mod")
            {
                foreach (var export in ExportsIn(item.Children)) yield return export;
            }
        }
    }

    /// <summary>
    /// "wasm" for <c>#[wasm_bindgen]</c> (also inside <c>cfg_attr</c>) or <c>#[bitwarden_ffi::wasm_export]</c>, "uniffi" for
    /// <c>#[uniffi::export]</c>. Not JavaScript imports, tests, or foreign-implemented traits.
    /// </summary>
    public static string? Binding(IEnumerable<string> attributes)
    {
        foreach (var attribute in attributes)
        {
            if (attribute.Contains("wasm_bindgen_test") || attribute.Contains("typescript_custom_section") || attribute.Contains("wasm_import")) continue;
            if (attribute.Contains("wasm_bindgen") || attribute.Contains("wasm_export")) return "wasm";
            if (attribute.Contains("uniffi : : export") && !attribute.Contains("with_foreign")) return "uniffi";
        }
        return null;
    }
}

/// <summary>
/// The SDK at one commit: its Rust files parsed and joined to rust-analyzer's SCIP index of that commit, which knows
/// what every name binds to. Answers "what uses this symbol" for the caller walk.
/// </summary>
public sealed class RustWorkspace
{
    readonly Dictionary<string, List<string>> callers = [];
    readonly Dictionary<string, bool> dynTraits = [];
    readonly HashSet<string> shipped;

    public RustWorkspace(ScipIndex index, IReadOnlyDictionary<string, string> sources)
    {
        Index = index;
        Sources = sources;
        shipped = Cargo.Shipped(sources.Where(s => s.Key.EndsWith("Cargo.toml", StringComparison.Ordinal)).ToDictionary());
        Files = sources.Where(s => s.Key.EndsWith(".rs", StringComparison.Ordinal))
            .ToDictionary(s => s.Key, s => new RustFile(s.Key, s.Value, index), StringComparer.Ordinal);
        foreach (var file in Files.Values.Where(f => !f.IsTestFile))
        {
            foreach (var (item, export) in file.Exports())
            {
                if (file.Symbol(item) is { } symbol) Exports[symbol] = export;
            }
        }
    }

    public ScipIndex Index { get; }

    /// <summary>Whether a file belongs to a crate linked into a binding (see <see cref="Cargo.Shipped"/>).</summary>
    public bool IsShipped(string path) => shipped.Any(folder => path.StartsWith(folder + "/", StringComparison.Ordinal));

    /// <summary>The Rust files and Cargo manifests at the commit, by repo-relative path.</summary>
    public IReadOnlyDictionary<string, string> Sources { get; }
    public IReadOnlyDictionary<string, RustFile> Files { get; }
    public Dictionary<string, Export> Exports { get; } = [];

    /// <summary>
    /// The symbols whose code uses <paramref name="symbol"/>, outside tests:
    /// <list type="bullet">
    /// <item>the item around each reference (a field or variant when the reference is in one); a reference in an impl's
    /// header or attributes (<c>impl From&lt;X&gt; for Y</c>, <c>#[wasm_export]</c>) is used by every method of the impl.
    /// References in <c>use</c> declarations don't count: they only name.</item>
    /// <item>a field's or variant's type, for a field of a type that's serialized or crosses the FFI (data, read
    /// without code naming the field); variants always.</item>
    /// <item>for a method of a trait impl, its self type: implicit calls (<c>?</c>'s <c>From</c>, <c>try_into</c>,
    /// <c>Display</c>, <c>Drop</c>, generic helpers like <c>KeyStore::decrypt</c>) run wherever the type is used. And the
    /// trait's method when the trait is used as <c>dyn</c>: calls through it reach every impl.</item>
    /// </list>
    /// </summary>
    public IReadOnlyList<string> Callers(string symbol)
    {
        if (callers.TryGetValue(symbol, out var cached)) return cached;
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var reference in Index.References.GetValueOrDefault(symbol) ?? [])
        {
            if (!Files.TryGetValue(reference.Path, out var file) || file.IsTestFile) continue;
            var chain = file.Chain(reference.Pos);
            if (chain.Any(i => i.IsTest) || chain.LastOrDefault() is null or { Kind: "use" }) continue;
            var inner = chain[^1];
            if (inner.Kind == "impl" && reference.Pos < inner.BodyStart)
            {
                result.UnionWith(inner.Children.Where(c => c.Kind == "fn").Select(file.Symbol).OfType<string>());
                continue;
            }
            var definition = Index.Enclosing(reference.Path, reference.Pos);
            var enclosing = definition is not null && inner.Contains(definition.Start) ? definition.Symbol : file.Symbol(inner);
            if (enclosing is not null && enclosing != symbol) result.Add(enclosing);
        }

        var descriptors = Scip.Descriptors(symbol);
        if (Scip.Parent(symbol) is { } parent && (descriptors.EndsWith('#') || IsData(parent)))
        {
            result.Add(parent);
        }
        if (TraitImpl(symbol) is var (self, trait))
        {
            if (self is not null && Index.Definitions.ContainsKey(self)) result.Add(self);
            if (trait is not null && Index.Definitions.ContainsKey(trait) && IsUsedAsDyn(trait)) result.Add($"{trait}{Scip.Name(symbol)}().");
        }
        return callers[symbol] = [.. result];
    }

    /// <summary>For a method in <c>impl Trait for Type</c>: the type's and the trait's symbols.</summary>
    (string? Self, string? Trait)? TraitImpl(string symbol)
    {
        if (!Scip.Descriptors(symbol).Contains("impl#[") || Index.Definitions.GetValueOrDefault(symbol) is not [var definition, ..]) return null;
        if (!Files.TryGetValue(definition.Path, out var file)) return null;
        var impl = file.Chain(definition.Name).LastOrDefault(i => i.Kind == "impl");
        if (impl?.Trait is null) return null;
        return (file.ReferenceAt(impl.SelfPos), file.ReferenceAt(impl.TraitPos));
    }

    /// <summary>Whether code holds the trait as <c>dyn Trait</c> anywhere, so a call can reach any impl.</summary>
    bool IsUsedAsDyn(string trait)
    {
        if (dynTraits.TryGetValue(trait, out var known)) return known;
        var dyn = (Index.References.GetValueOrDefault(trait) ?? []).Any(r =>
            Files.TryGetValue(r.Path, out var file) && r.Pos.Line < file.Lines.Length
            && Regex.IsMatch(file.Lines[r.Pos.Line][..Math.Min(r.Pos.Column, file.Lines[r.Pos.Line].Length)], @"\bdyn\s+(\w+::)*$"));
        return dynTraits[trait] = dyn;
    }

    /// <summary>A type that serialization or the FFI reads field by field: derives serde or tsify, or is a uniffi or wasm type.</summary>
    bool IsData(string type)
    {
        if (Index.Definitions.GetValueOrDefault(type) is not [var definition, ..] || !Files.TryGetValue(definition.Path, out var file)) return false;
        var item = file.Chain(definition.Name).LastOrDefault();
        return item is not null && item.Attributes.Any(a => Regex.IsMatch(a, "Serialize|Deserialize|Tsify|uniffi|wasm_record|wasm_object|wasm_bindgen"));
    }

    /// <summary>Type definitions with this name: an added impl's self type, which the index of the base can't resolve.</summary>
    public IEnumerable<string> TypesNamed(string name) =>
        Index.Definitions.Keys.Where(s => s.EndsWith($"/{name}#", StringComparison.Ordinal) && !Scip.IsModule(s));
}
