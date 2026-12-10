using System.Text;

namespace TraceRoute.Sdk;

/// <summary>A definition in a SCIP index: the symbol, where its name is, and the span of the whole item.</summary>
public sealed record ScipDefinition(string Symbol, string Path, Pos Name, Pos Start, Pos End);

/// <summary>A reference to a symbol: a use, never its definition.</summary>
public readonly record struct ScipReference(string Path, Pos Pos);

/// <summary>
/// The parts of a SCIP index (https://github.com/sourcegraph/scip, written by <c>rust-analyzer scip</c>) the SDK
/// trace needs: definitions with their enclosing spans, and references. Locals are dropped. A hand-rolled protobuf
/// reader: the schema's few fields don't earn a code generator.
/// </summary>
public sealed class ScipIndex
{
    const int DefinitionRole = 1;

    public Dictionary<string, List<ScipDefinition>> DefinitionsByPath { get; } = [];
    public Dictionary<string, List<ScipDefinition>> Definitions { get; } = [];
    public Dictionary<string, List<ScipReference>> References { get; } = [];
    public Dictionary<string, List<(string Symbol, Pos Pos)>> ReferencesByPath { get; } = [];

    public static ScipIndex Load(string path)
    {
        var index = new ScipIndex();
        var bytes = File.ReadAllBytes(path);
        var symbols = new Dictionary<string, string>(StringComparer.Ordinal); // interning: each symbol string is kept once
        var reader = new Reader(bytes, 0, bytes.Length);
        while (reader.Next(out var field, out var wire))
        {
            if (field == 2 && wire == 2) index.ReadDocument(reader.Bytes(), symbols);
            else reader.Skip(wire);
        }
        foreach (var list in index.DefinitionsByPath.Values)
        {
            list.Sort((a, b) => a.Start.CompareTo(b.Start));
        }
        return index;
    }

    void ReadDocument(Reader document, Dictionary<string, string> symbols)
    {
        var path = "";
        var occurrences = new List<(string Symbol, int Roles, int[] Range, int[] Enclosing)>();
        while (document.Next(out var field, out var wire))
        {
            if (field == 1 && wire == 2) path = document.String();
            else if (field == 2 && wire == 2) occurrences.Add(ReadOccurrence(document.Bytes(), symbols));
            else document.Skip(wire);
        }
        var definitions = new List<ScipDefinition>();
        var references = ReferencesByPath[path] = [];
        foreach (var (symbol, roles, range, enclosing) in occurrences)
        {
            if (symbol.Length == 0 || symbol.StartsWith("local ", StringComparison.Ordinal)) continue;
            var name = new Pos(range[0], range[1]);
            if ((roles & DefinitionRole) != 0)
            {
                var span = enclosing.Length >= 3 ? enclosing : range;
                var definition = new ScipDefinition(symbol, path, name, new Pos(span[0], span[1]), span.Length == 4 ? new Pos(span[2], span[3]) : new Pos(span[0], span[2]));
                definitions.Add(definition);
                Add(Definitions, symbol, definition);
            }
            else
            {
                Add(References, symbol, new ScipReference(path, name));
                references.Add((symbol, name));
            }
        }
        DefinitionsByPath[path] = definitions;
    }

    static (string, int, int[], int[]) ReadOccurrence(Reader occurrence, Dictionary<string, string> symbols)
    {
        string symbol = "";
        int roles = 0;
        List<int> range = [], enclosing = [];
        while (occurrence.Next(out var field, out var wire))
        {
            switch (field)
            {
                case 1: occurrence.Ints(wire, range); break;
                case 2:
                    var text = occurrence.String();
                    symbol = symbols.TryGetValue(text, out var interned) ? interned : symbols[text] = text;
                    break;
                case 3 when wire == 0: roles = (int)occurrence.Varint(); break;
                case 7: occurrence.Ints(wire, enclosing); break;
                default: occurrence.Skip(wire); break;
            }
        }
        return (symbol, roles, [.. range], [.. enclosing]);
    }

    static void Add<T>(Dictionary<string, List<T>> map, string key, T value)
    {
        if (!map.TryGetValue(key, out var list)) map[key] = list = [];
        list.Add(value);
    }

    /// <summary>The innermost definition whose span contains <paramref name="pos"/>, other than a module.</summary>
    public ScipDefinition? Enclosing(string path, Pos pos)
    {
        if (!DefinitionsByPath.TryGetValue(path, out var definitions)) return null;
        ScipDefinition? best = null;
        foreach (var definition in definitions)
        {
            if (definition.Start > pos) break;
            if (pos <= definition.End && !Scip.IsModule(definition.Symbol) && (best is null || definition.Start >= best.Start)) best = definition;
        }
        return best;
    }

    ref struct Reader(byte[] bytes, int position, int end)
    {
        int position = position;
        readonly int end = end;

        public bool Next(out int field, out int wire)
        {
            field = wire = 0;
            if (position >= end) return false;
            var key = Varint();
            (field, wire) = ((int)(key >> 3), (int)(key & 7));
            return true;
        }

        public ulong Varint()
        {
            ulong result = 0;
            for (var shift = 0; ; shift += 7)
            {
                var b = bytes[position++];
                result |= (ulong)(b & 0x7f) << shift;
                if (b < 0x80) return result;
            }
        }

        public Reader Bytes()
        {
            var length = (int)Varint();
            var inner = new Reader(bytes, position, position + length);
            position += length;
            return inner;
        }

        public string String()
        {
            var length = (int)Varint();
            var text = Encoding.UTF8.GetString(bytes, position, length);
            position += length;
            return text;
        }

        public void Ints(int wire, List<int> into)
        {
            if (wire == 0)
            {
                into.Add((int)Varint());
                return;
            }
            var packed = Bytes();
            while (packed.position < packed.end) into.Add((int)packed.Varint());
        }

        public void Skip(int wire)
        {
            switch (wire)
            {
                case 0: Varint(); break;
                case 1: position += 8; break;
                case 2:
                    var length = (int)Varint(); // not "position += Varint()": that adds to the position before the length
                    position += length;
                    break;
                case 5: position += 4; break;
                default: throw new InvalidDataException($"Unsupported protobuf wire type {wire}.");
            }
        }
    }
}

/// <summary>Reading rust-analyzer's SCIP symbols: <c>rust-analyzer cargo &lt;crate&gt; &lt;version&gt; &lt;descriptors&gt;</c>.</summary>
public static class Scip
{
    /// <summary>The descriptors: <c>folder/create/impl#[FoldersClient]create().</c></summary>
    public static string Descriptors(string symbol)
    {
        var space = 0;
        for (var i = 0; i < symbol.Length; i++)
        {
            if (symbol[i] == '`') i = symbol.IndexOf('`', i + 1); // a backticked name may hold spaces
            else if (symbol[i] == ' ' && ++space == 4) return symbol[(i + 1)..];
        }
        return symbol;
    }

    public static string Crate(string symbol) => symbol.Split(' ') is [_, _, var crate, ..] ? crate : "";

    public static bool IsModule(string symbol) => symbol.EndsWith('/');

    /// <summary>The item's own name: <c>create</c> for <c>folder/create/impl#[FoldersClient]create().</c>.</summary>
    public static string Name(string symbol)
    {
        var d = symbol.EndsWith("().", StringComparison.Ordinal) ? symbol[..^3] : symbol.TrimEnd('.', '#', '!', '/');
        return d[(d.LastIndexOfAny(['/', '#', ']', ' ']) + 1)..];
    }

    /// <summary>The type a field (<c>X#f.</c>) or enum variant (<c>E#V#</c>) belongs to, else null.</summary>
    public static string? Parent(string symbol)
    {
        if (symbol.EndsWith("().", StringComparison.Ordinal) || !(symbol.EndsWith('.') || symbol.EndsWith('#'))) return null;
        var d = symbol[..^1];
        var at = d.LastIndexOfAny(['/', '#', ']']);
        return at > 0 && d[at] == '#' && !d[..(at + 1)].EndsWith("impl#", StringComparison.Ordinal) ? d[..(at + 1)] : null;
    }
}
