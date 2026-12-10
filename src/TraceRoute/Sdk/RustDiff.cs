namespace TraceRoute.Sdk;

/// <summary>
/// A changed item of a Rust file: <see cref="Old"/> is its base version, <see cref="New"/> its head version, null
/// where it doesn't exist. <see cref="Impl"/> is the impl block around it (either side), for its self type and trait.
/// </summary>
public sealed record RustChange(string Path, string Kind, RustItem? Old, RustItem? New, RustItem? Impl)
{
    public RustItem Item => New ?? Old!;
    public string Display => Impl is null ? Item.Kind is "use" or "macro call" ? Item.Text : Item.Name : $"{Impl.Name}::{Item.Name}";
}

/// <summary>
/// Compares two versions of a Rust file item by item, ignoring comments, whitespace and tests. An impl, trait or
/// module whose own header or attributes changed (<c>#[wasm_export]</c>, a trait's bounds, a <c>cfg</c>) changes all of
/// its members.
/// </summary>
public static class RustDiff
{
    static readonly HashSet<string> Containers = ["impl", "trait", "mod", "extern"];

    public static List<RustChange> Compare(string path, IReadOnlyList<RustItem> old, IReadOnlyList<RustItem> @new)
    {
        var changes = new List<RustChange>();
        Compare(path, old, @new, null, null, changes);
        return changes;
    }

    static void Compare(string path, IReadOnlyList<RustItem> old, IReadOnlyList<RustItem> @new, RustItem? oldParent, RustItem? newParent, List<RustChange> into)
    {
        var olds = Keyed(old);
        var news = Keyed(@new);
        foreach (var key in olds.Keys.Union(news.Keys))
        {
            var o = olds.GetValueOrDefault(key);
            var n = news.GetValueOrDefault(key);
            if (o?.IsTest == true || n?.IsTest == true) continue;
            if (o is not null && n is not null)
            {
                if (!Containers.Contains(o.Kind))
                {
                    if (o.Text != n.Text) into.Add(new RustChange(path, "modified", o, n, Impl(oldParent, newParent)));
                    continue;
                }
                if (o.Text != n.Text)
                {
                    if (o.Kind == "trait") into.Add(new RustChange(path, "modified", o, n, null));
                    Everything(path, "modified", o, n, into);
                }
                Compare(path, o.Children, n.Children, o, n, into);
            }
            else if (Containers.Contains((o ?? n)!.Kind))
            {
                if ((o ?? n)!.Kind == "trait") into.Add(new RustChange(path, o is null ? "added" : "removed", o, n, null));
                Everything(path, o is null ? "added" : "removed", o, n, into);
            }
            else
            {
                into.Add(new RustChange(path, o is null ? "added" : "removed", o, n, Impl(oldParent, newParent)));
            }
        }
    }

    /// <summary>Every item inside a container that changed as a whole, paired by key where both sides have it.</summary>
    static void Everything(string path, string kind, RustItem? old, RustItem? @new, List<RustChange> into)
    {
        var olds = Keyed(old?.Children ?? []);
        var news = Keyed(@new?.Children ?? []);
        foreach (var key in olds.Keys.Union(news.Keys))
        {
            var (o, n) = (olds.GetValueOrDefault(key), news.GetValueOrDefault(key));
            if (o?.IsTest == true || n?.IsTest == true) continue;
            var itemKind = o is null ? "added" : n is null ? "removed" : kind;
            if (Containers.Contains((o ?? n)!.Kind)) Everything(path, itemKind, o, n, into);
            else into.Add(new RustChange(path, itemKind, o, n, Impl(old, @new)));
        }
    }

    static RustItem? Impl(RustItem? old, RustItem? @new) => (@new ?? old) is { Kind: "impl" } impl ? impl : null;

    /// <summary>Items by kind and name (an impl by its trait and type, a use or macro call by its text), numbered when repeated.</summary>
    static Dictionary<string, RustItem> Keyed(IReadOnlyList<RustItem> items)
    {
        var keyed = new Dictionary<string, RustItem>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            var key = item.Kind switch
            {
                "impl" => item.Text[(string.Join(' ', item.Attributes).Length)..].Trim(), // the header: impl From<A> for E and impl From<B> for E differ
                "use" or "macro call" or "extern" => $"{item.Kind} {item.Text}",
                _ => $"{item.Kind} {item.Name}",
            };
            var unique = key;
            for (var n = 2; !keyed.TryAdd(unique, item); n++) unique = $"{key} #{n}";
        }
        return keyed;
    }

    /// <summary>
    /// What each name a file imports binds to: <c>c</c> → <c>a::b</c> for <c>use a::{b as c};</c>. A name imported on
    /// both sides from different paths now means something else in unchanged code (a move or a swap).
    /// </summary>
    public static Dictionary<string, string> Imports(IEnumerable<RustItem> items)
    {
        var imports = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var use in items.Where(i => i.Kind == "use"))
        {
            var tokens = use.Text[(string.Join(' ', use.Attributes).Length)..].Split(' ', StringSplitOptions.RemoveEmptyEntries).SkipWhile(t => t != "use").Skip(1).ToList();
            var path = new List<string>();
            var groups = new Stack<int>();
            string? alias = null;
            var leaf = false; // a name since the last bind or brace, not a group just closed
            foreach (var token in tokens)
            {
                switch (token)
                {
                    case ":": break;
                    case "as": alias = ""; break;
                    case "{": groups.Push(path.Count); leaf = false; break;
                    case "," or "}" or ";":
                        Bind();
                        if (token == "}" && groups.Count > 0) groups.Pop();
                        break;
                    default:
                        if (alias is "") alias = token;
                        else path.Add(token);
                        leaf = true;
                        break;
                }
            }
            continue;

            void Bind()
            {
                var depth = groups.Count > 0 ? groups.Peek() : 0;
                if (leaf && path.Count > depth)
                {
                    var name = alias is { Length: > 0 } ? alias : path[^1];
                    if (name is not ("self" or "*" or "_")) imports[name] = string.Join("::", path);
                }
                path.RemoveRange(depth, path.Count - depth);
                (alias, leaf) = (null, false);
            }
        }
        return imports;
    }
}
