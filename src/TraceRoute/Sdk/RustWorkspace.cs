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

    /// <summary>The source from <paramref name="start"/> up to <paramref name="end"/>, such as an item's signature.</summary>
    public string Between(Pos start, Pos end) => start.Line == end.Line
        ? Lines[start.Line][start.Column..end.Column]
        : string.Join('\n', [Lines[start.Line][start.Column..], .. Lines[(start.Line + 1)..end.Line], Lines[end.Line][..end.Column]]);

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
        var chain = Chain(item.NamePos);
        var parent = chain.Count > 1 ? chain[^2] : null;
        // A trait method under #[automock] has no definition of its own (the mock's claims its name), only references.
        if (parent?.Kind == "trait" && Symbol(parent) is { } trait && index.References.ContainsKey($"{trait}{item.Name}()."))
        {
            return $"{trait}{item.Name}().";
        }
        // Neither has a method of an impl a proc macro rewrote (#[bitwarden_ffi::wasm_export]): it gets the symbol
        // rust-analyzer would give it, after the self type's module, so references in its body still have a caller.
        if (parent is { Kind: "impl", Trait: null } && ReferenceAt(parent.SelfPos) is { } self)
        {
            var descriptors = Scip.Descriptors(self);
            return $"{self[..^descriptors.Length]}{descriptors[..(descriptors.LastIndexOf('/') + 1)]}impl#[{parent.Name}]{item.Name}().";
        }
        return null;
    }

    /// <summary>The symbol referenced at a position, such as an impl's trait or self type.</summary>
    public string? ReferenceAt(Pos pos) => index?.ReferencesByPath.GetValueOrDefault(path)?.FirstOrDefault(r => r.Pos.Line == pos.Line && r.Pos.Column == pos.Column).Symbol;

    /// <summary>The functions the file exports, with the items they are, outside tests.</summary>
    public IEnumerable<(RustItem Item, Export Export)> Exports() => ExportsIn(Items);

    static IEnumerable<(RustItem, Export)> ExportsIn(IReadOnlyList<RustItem> items)
    {
        foreach (var item in items.Where(i => !i.IsTest))
        {
            foreach (var binding in Bindings(item.Attributes))
            {
                // UniFFI exports every function it's given; wasm-bindgen only the pub ones.
                if (item.Kind == "impl" && item.Trait is null)
                {
                    foreach (var method in item.Children.Where(c => c is { Kind: "fn", IsTest: false } && (c.IsPublic || binding == "uniffi")))
                    {
                        yield return (method, new Export(binding, $"{item.Name}.{method.Name}"));
                    }
                }
                else if (item.Kind == "fn" && (item.IsPublic || binding == "uniffi")) yield return (item, new Export(binding, item.Name));
            }
            if (item.Kind == "mod")
            {
                foreach (var export in ExportsIn(item.Children)) yield return export;
            }
        }
    }

    /// <summary>
    /// "wasm" for <c>#[wasm_bindgen]</c> (also inside <c>cfg_attr</c>) or <c>#[bitwarden_ffi::wasm_export]</c>, "uniffi" for
    /// <c>#[uniffi::export]</c>, or both. Not JavaScript imports, tests, or foreign-implemented traits.
    /// </summary>
    public static IEnumerable<string> Bindings(IEnumerable<string> attributes)
    {
        var bindings = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var attribute in attributes)
        {
            if (attribute.Contains("wasm_bindgen_test") || attribute.Contains("typescript_custom_section") || attribute.Contains("wasm_import")) continue;
            if (attribute.Contains("wasm_bindgen") || attribute.Contains("wasm_export")) bindings.Add("wasm");
            if (attribute.Contains("uniffi : : export") && !attribute.Contains("with_foreign")) bindings.Add("uniffi");
        }
        return bindings;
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
    readonly Dictionary<string, int> impls = [];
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
                if (file.Symbol(item) is not { } symbol) continue;
                if (!Exports.TryGetValue(symbol, out var exports)) Exports[symbol] = exports = [];
                exports.Add(export);
            }
        }
    }

    public ScipIndex Index { get; }

    /// <summary>Whether a file belongs to a crate linked into a binding (see <see cref="Cargo.Shipped"/>).</summary>
    public bool IsShipped(string path) => shipped.Any(folder => path.StartsWith(folder + "/", StringComparison.Ordinal));

    /// <summary>The Rust files and Cargo manifests at the commit, by repo-relative path.</summary>
    public IReadOnlyDictionary<string, string> Sources { get; }
    public IReadOnlyDictionary<string, RustFile> Files { get; }
    public Dictionary<string, List<Export>> Exports { get; } = [];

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
    /// trait's method when a call through it can run this impl (see <see cref="Dispatches"/>), or else the calls to it
    /// from code generic over the trait.</item>
    /// </list>
    /// </summary>
    public IReadOnlyList<string> Callers(string symbol)
    {
        if (callers.TryGetValue(symbol, out var cached)) return cached;
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var reference in Index.References.GetValueOrDefault(symbol) ?? []) result.UnionWith(Users(reference, symbol, null));

        var descriptors = Scip.Descriptors(symbol);
        if (Scip.Parent(symbol) is { } parent && (descriptors.EndsWith('#') || IsData(parent)))
        {
            result.Add(parent);
        }
        if (TraitImpl(symbol) is var (self, trait))
        {
            var method = trait is not null && Index.Definitions.ContainsKey(trait) ? $"{trait}{Scip.Name(symbol)}()." : null;
            if (method is not null && Dispatches(trait!))
            {
                result.Add(method);
            }
            else
            {
                if (self is not null && Index.Definitions.ContainsKey(self)) result.Add(self);
                foreach (var reference in method is null ? [] : Index.References.GetValueOrDefault(method) ?? []) result.UnionWith(Users(reference, method!, Scip.Name(trait!)));
            }
        }
        return callers[symbol] = [.. result];
    }

    /// <summary>
    /// The items whose code holds a reference to <paramref name="symbol"/>, outside tests and <c>use</c>. With
    /// <paramref name="bound"/>, only in blanket impls over that trait (<c>impl&lt;H: Bound&gt; Erased for H</c>): the
    /// adapters that erase a type behind another trait, so calls through that one can run any impl of the bound. Other
    /// generic code (<c>KeyStore::encrypt&lt;T: Bound&gt;</c>, <c>impl&lt;T: Bound&gt; Bound for Option&lt;T&gt;</c>) is
    /// called with other types too, and where it's called with this one the self type is named.
    /// </summary>
    IEnumerable<string> Users(ScipReference reference, string symbol, string? bound)
    {
        if (!Files.TryGetValue(reference.Path, out var file) || file.IsTestFile) return [];
        var chain = file.Chain(reference.Pos);
        if (chain.Any(i => i.IsTest) || chain.LastOrDefault() is null or { Kind: "use" }) return [];
        if (bound is not null && !chain.Any(i => i.Kind == "impl" && IsBlanket(file.Between(i.Start, i.BodyStart), i.Name, bound))) return [];
        var inner = chain[^1];
        if (inner.Kind == "impl" && reference.Pos < inner.BodyStart) return inner.Children.Where(c => c.Kind == "fn").Select(file.Symbol).OfType<string>();
        var definition = Index.Enclosing(reference.Path, reference.Pos);
        var enclosing = definition is not null && inner.Contains(definition.Start) ? definition.Symbol : file.Symbol(inner);
        return enclosing is not null && enclosing != symbol ? [enclosing] : [];
    }

    /// <summary>Whether an impl's header makes its self type a type parameter bound by <paramref name="bound"/>.</summary>
    static bool IsBlanket(string header, string self, string bound) =>
        Regex.IsMatch(header, $@"\bimpl\s*<[^>]*\b{Regex.Escape(self)}\b") && Regex.IsMatch(header, $@"\b{Regex.Escape(self)}\s*:[^{{;]*?\b{Regex.Escape(bound)}\b");

    /// <summary>For a method in <c>impl Trait for Type</c>: the type's and the trait's symbols.</summary>
    (string? Self, string? Trait)? TraitImpl(string symbol)
    {
        if (!Scip.Descriptors(symbol).Contains("impl#[") || Index.Definitions.GetValueOrDefault(symbol) is not [var definition, ..]) return null;
        if (!Files.TryGetValue(definition.Path, out var file)) return null;
        var impl = file.Chain(definition.Name).LastOrDefault(i => i.Kind == "impl");
        if (impl?.Trait is null) return null;
        return (file.ReferenceAt(impl.SelfPos), file.ReferenceAt(impl.TraitPos));
    }

    /// <summary>
    /// Whether a call through the trait's method can run this impl's: code holds the trait as <c>dyn Trait</c>, or this
    /// is its only impl outside tests, so generic code (<c>C: Trait</c>) has no other to call.
    /// </summary>
    bool Dispatches(string trait)
    {
        if (IsUsedAsDyn(trait)) return true;
        if (!impls.TryGetValue(trait, out var count))
        {
            impls[trait] = count = (Index.References.GetValueOrDefault(trait) ?? []).Count(r =>
                Files.TryGetValue(r.Path, out var file) && !file.IsTestFile && file.Chain(r.Pos) is var chain
                && chain.LastOrDefault() is { Kind: "impl" } impl && impl.TraitPos == r.Pos && !chain.Any(i => i.IsTest));
        }
        return count == 1;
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

    /// <summary>
    /// The method <paramref name="method"/> of the traits named <paramref name="trait"/> that code holds as <c>dyn</c>:
    /// where a method of a new impl runs from, once changed code registers it.
    /// </summary>
    public IEnumerable<string> DynTraitMethods(string trait, string method) =>
        TypesNamed(trait[(trait.LastIndexOf(':') + 1)..]).Where(IsUsedAsDyn).Select(t => $"{t}{method}().")
            .Where(m => Index.Definitions.ContainsKey(m) || Index.References.ContainsKey(m));

    /// <summary>A type that serialization or the FFI reads field by field: derives serde or tsify, or is a uniffi or wasm type.</summary>
    bool IsData(string type)
    {
        if (Index.Definitions.GetValueOrDefault(type) is not [var definition, ..] || !Files.TryGetValue(definition.Path, out var file)) return false;
        var item = file.Chain(definition.Name).LastOrDefault();
        return item is not null && item.Attributes.Any(a => Regex.IsMatch(a, "Serialize|Deserialize|Tsify|uniffi|wasm_record|wasm_object|wasm_bindgen"));
    }

    /// <summary>Type definitions with this name: an added impl's self type, which the index of the base can't resolve.</summary>
    public IEnumerable<string> TypesNamed(string name) =>
        Index.Definitions.Keys.Where(s => s.EndsWith('#') && Scip.Name(s) == name && Scip.Parent(s) is null && !Scip.Descriptors(s).Contains(']'));
}
