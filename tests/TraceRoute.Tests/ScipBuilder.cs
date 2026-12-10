using System.Text;
using TraceRoute.Sdk;

namespace TraceRoute.Tests;

/// <summary>Writes SCIP protobuf: definitions with their item's span as the enclosing range, and references.</summary>
sealed class ScipBuilder
{
    readonly Dictionary<string, List<byte[]>> documents = [];

    public ScipBuilder Define(string path, string text, string name, string symbol)
    {
        var item = RustSource.Parse(text).SelectMany(i => i.Descendants().Prepend(i)).First(i => i.Name == name && i.Kind != "impl");
        return Add(path, symbol, 1, item.NamePos, name.Length, [item.Start.Line, item.Start.Column, item.End.Line, item.End.Column + 1]);
    }

    /// <summary>A definition at a piece of text, like one a macro call expands into.</summary>
    public ScipBuilder DefineAt(string path, string text, string needle, string symbol)
    {
        var pos = PosOf(text, needle, 1);
        return Add(path, symbol, 1, pos, needle.TakeWhile(char.IsLetterOrDigit).Count(), [pos.Line, pos.Column, pos.Line, pos.Column + needle.Length]);
    }

    public ScipBuilder Reference(string path, string text, string needle, string symbol, int occurrence = 1)
    {
        return Add(path, symbol, 0, PosOf(text, needle, occurrence), needle.TakeWhile(char.IsLetterOrDigit).Count(), []);
    }

    static Pos PosOf(string text, string needle, int occurrence)
    {
        var at = -1;
        for (var n = 0; n < occurrence; n++) at = text.IndexOf(needle, at + 1, StringComparison.Ordinal);
        return new Pos(text[..at].Count(c => c == '\n'), at - (text.LastIndexOf('\n', Math.Max(at - 1, 0)) + 1));
    }

    ScipBuilder Add(string path, string symbol, int roles, Pos pos, int length, int[] enclosing)
    {
        var occurrence = new List<byte>();
        Field(occurrence, 1, Packed([pos.Line, pos.Column, pos.Column + length]));
        Field(occurrence, 2, Encoding.UTF8.GetBytes($"rust-analyzer cargo {symbol.Replace(" ", " 1.0.0 ")}"));
        if (roles != 0) Varint(occurrence, 3 << 3, roles);
        if (enclosing.Length > 0) Field(occurrence, 7, Packed(enclosing));
        if (!documents.TryGetValue(path, out var list)) documents[path] = list = [];
        list.Add([.. occurrence]);
        return this;
    }

    public ScipIndex Build()
    {
        var index = new List<byte>();
        foreach (var (path, occurrences) in documents)
        {
            var document = new List<byte>();
            Field(document, 1, Encoding.UTF8.GetBytes(path));
            foreach (var occurrence in occurrences) Field(document, 2, occurrence);
            Field(index, 2, [.. document]);
        }
        var file = Path.GetTempFileName();
        File.WriteAllBytes(file, [.. index]);
        try
        {
            return ScipIndex.Load(file);
        }
        finally
        {
            File.Delete(file);
        }
    }

    static byte[] Packed(int[] values)
    {
        var bytes = new List<byte>();
        foreach (var value in values) Raw(bytes, (ulong)value);
        return [.. bytes];
    }

    static void Field(List<byte> into, int field, byte[] value)
    {
        Raw(into, (ulong)(field << 3 | 2));
        Raw(into, (ulong)value.Length);
        into.AddRange(value);
    }

    static void Varint(List<byte> into, int key, int value)
    {
        Raw(into, (ulong)key);
        Raw(into, (ulong)value);
    }

    static void Raw(List<byte> into, ulong value)
    {
        for (; value >= 0x80; value >>= 7) into.Add((byte)(value | 0x80));
        into.Add((byte)value);
    }
}
