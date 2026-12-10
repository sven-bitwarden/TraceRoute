using System.Text;
using System.Text.RegularExpressions;

namespace TraceRoute.Sdk;

/// <summary>A 0-based position, in UTF-16 code units from the line start, like SCIP's ranges on ASCII lines.</summary>
public readonly record struct Pos(int Line, int Column) : IComparable<Pos>
{
    public int CompareTo(Pos other) => Line != other.Line ? Line.CompareTo(other.Line) : Column.CompareTo(other.Column);
    public static bool operator <(Pos a, Pos b) => a.CompareTo(b) < 0;
    public static bool operator >(Pos a, Pos b) => a.CompareTo(b) > 0;
    public static bool operator <=(Pos a, Pos b) => a.CompareTo(b) <= 0;
    public static bool operator >=(Pos a, Pos b) => a.CompareTo(b) >= 0;
}

public readonly record struct Token(string Text, Pos Pos, bool IsLiteral = false);

/// <summary>
/// An item of a Rust file: a function, type, trait, impl, module, use, const, macro... with its attributes.
/// <see cref="Text"/> is its tokens without comments, for comparing two versions; for an impl, trait, module or extern
/// block it's only the attributes and header, and the members are <see cref="Children"/>.
/// </summary>
public sealed partial record RustItem(
    string Kind,
    string Name,
    Pos NamePos,
    Pos Start,
    Pos End,
    Pos BodyStart,
    IReadOnlyList<string> Attributes,
    bool IsPublic,
    string Text,
    IReadOnlyList<RustItem> Children,
    string? Trait = null,
    Pos TraitPos = default,
    Pos SelfPos = default)
{
    public bool Contains(Pos pos) => Start <= pos && pos <= End;

    /// <summary>Test code: <c>#[cfg(test)]</c> (alone or in an <c>all(...)</c>) or a test attribute.</summary>
    public bool IsTest => Attributes.Any(a =>
        a is "# [ test ]" or "# [ wasm_bindgen_test ]" || a.EndsWith(": : test ]", StringComparison.Ordinal) || a.StartsWith("# [ cfg ( test", StringComparison.Ordinal)
        || a.StartsWith("# [ cfg ( all ( test", StringComparison.Ordinal) || TestSupport().IsMatch(a));

    /// <summary><c>#[cfg(any(test, feature = "test-support"))]</c>: test helpers that the bindings don't enable.</summary>
    [GeneratedRegex(@"^# \[ cfg \( any \( test , feature = ""[\w-]*test[\w-]*"" \) \) \]$")]
    private static partial Regex TestSupport();

    public IEnumerable<RustItem> Descendants() => Children.SelectMany(child => child.Descendants().Prepend(child));
}

/// <summary>A small Rust lexer and item parser: enough to diff items and find their spans and attributes.</summary>
public static class RustSource
{
    static readonly HashSet<string> Containers = ["impl", "trait", "mod"];

    public static IReadOnlyList<RustItem> Parse(string text)
    {
        var tokens = Tokenize(text);
        var i = 0;
        return Items(tokens, ref i, tokens.Count);
    }

    public static List<Token> Tokenize(string text)
    {
        var tokens = new List<Token>();
        int i = 0, line = 0, lineStart = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (c == '\n')
            {
                line++;
                lineStart = ++i;
                continue;
            }
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }
            var pos = new Pos(line, i - lineStart);
            var start = i;
            if (c == '/' && At(i + 1) == '/')
            {
                while (i < text.Length && text[i] != '\n') i++;
                continue;
            }
            if (c == '/' && At(i + 1) == '*')
            {
                var depth = 0;
                do
                {
                    if (text[i] == '/' && At(i + 1) == '*') { depth++; i += 2; }
                    else if (text[i] == '*' && At(i + 1) == '/') { depth--; i += 2; }
                    else Advance();
                }
                while (depth > 0 && i < text.Length);
                continue;
            }
            if (IsRawString(i, out var hashes, out var quote))
            {
                i = quote + 1;
                var close = "\"" + new string('#', hashes);
                while (i < text.Length && string.CompareOrdinal(text, i, close, 0, close.Length) != 0) Advance();
                i = Math.Min(text.Length, i + close.Length);
                tokens.Add(new Token(text[start..i], pos, true));
                continue;
            }
            if (c == '"' || (c is 'b' or 'c' && At(i + 1) == '"'))
            {
                i = c == '"' ? i + 1 : i + 2;
                while (i < text.Length && text[i] != '"')
                {
                    if (text[i] == '\\') Advance();
                    if (i < text.Length) Advance();
                }
                i++;
                tokens.Add(new Token(text[start..Math.Min(i, text.Length)], pos, true));
                continue;
            }
            if (c == '\'' || (c == 'b' && At(i + 1) == '\''))
            {
                var q = c == '\'' ? i : i + 1;
                if (At(q + 1) == '\\' || At(q + 2) == '\'' || (char.IsHighSurrogate(At(q + 1)) && At(q + 3) == '\''))
                {
                    i = q + 1;
                    while (i < text.Length && text[i] != '\'')
                    {
                        if (text[i] == '\\') i++;
                        i++;
                    }
                    i++;
                    tokens.Add(new Token(text[start..Math.Min(i, text.Length)], pos, true));
                    continue;
                }
                if (c == '\'')
                {
                    i++;
                    while (i < text.Length && IsIdent(text[i])) i++;
                    tokens.Add(new Token(text[start..i], pos));
                    continue;
                }
            }
            if (IsIdent(c))
            {
                var number = char.IsAsciiDigit(c);
                while (i < text.Length && (IsIdent(text[i]) || (text[i] == '#' && i == start + 1 && c == 'r') || (number && text[i] == '.' && char.IsAsciiDigit(At(i + 1))))) i++;
                tokens.Add(new Token(text[start..i].Replace("r#", ""), pos, number));
                continue;
            }
            i++;
            tokens.Add(new Token(c.ToString(), pos));
        }
        return tokens;

        char At(int k) => k < text.Length ? text[k] : '\0';

        void Advance()
        {
            if (text[i] == '\n')
            {
                line++;
                lineStart = i + 1;
            }
            i++;
        }

        bool IsRawString(int k, out int hashes, out int quote)
        {
            hashes = 0;
            quote = k;
            if (At(k) is 'b' or 'c' && At(k + 1) == 'r') k++;
            if (At(k) != 'r') return false;
            k++;
            while (At(k) == '#') { hashes++; k++; }
            quote = k;
            return At(k) == '"';
        }
    }

    static bool IsIdent(char c) => char.IsLetterOrDigit(c) || c == '_';

    static List<RustItem> Items(List<Token> t, ref int i, int end)
    {
        var items = new List<RustItem>();
        while (i < end)
        {
            var start = i;
            var attributes = new List<string>();
            while (i < end && t[i].Text == "#")
            {
                var inner = i + 1 < end && t[i + 1].Text == "!";
                var close = Matching(t, inner ? i + 2 : i + 1);
                if (!inner) attributes.Add(Join(t, i, close + 1));
                i = close + 1;
                if (inner) start = i;
            }
            if (i >= end) break;
            var isPublic = t[i].Text == "pub";
            if (isPublic)
            {
                i++;
                if (i < end && t[i].Text == "(") i = Matching(t, i) + 1;
            }
            while (i < end && IsQualifier(t, i)) i += t[i].Text == "extern" && i + 1 < end && t[i + 1].IsLiteral ? 2 : 1;
            if (i >= end) break;

            var keyword = t[i].Text;
            RustItem? item = keyword switch
            {
                "fn" or "struct" or "union" or "enum" or "trait" or "mod" or "type" or "const" or "static" when i + 1 < end && IsName(t[i + 1]) =>
                    Named(t, ref i, end, start, keyword, attributes, isPublic),
                "impl" => Impl(t, ref i, end, start, attributes, isPublic),
                "use" or "extern" => Statement(t, ref i, end, start, keyword, keyword, attributes, isPublic),
                "macro_rules" when i + 2 < end && t[i + 1].Text == "!" => MacroRules(t, ref i, end, start, attributes, isPublic),
                _ when IsName(t[i]) && MacroCall(t, i, end) is var bang and > 0 => Invocation(t, ref i, end, start, bang, attributes),
                _ => null,
            };
            if (item is null)
            {
                i = Math.Max(i + 1, start + 1);
                continue;
            }
            items.Add(item);
        }
        return items;
    }

    static bool IsName(Token token) => !token.IsLiteral && token.Text.Length > 0 && (char.IsLetter(token.Text[0]) || token.Text[0] == '_');

    static bool IsQualifier(List<Token> t, int i) => t[i].Text switch
    {
        "async" or "unsafe" or "default" or "auto" or "safe" => i + 1 < t.Count && t[i + 1].Text != "!",
        "const" => i + 1 < t.Count && t[i + 1].Text is "fn" or "unsafe" or "async" or "extern",
        "extern" => i + 1 < t.Count && (t[i + 1].IsLiteral && i + 2 < t.Count && t[i + 2].Text is "fn" or "unsafe") || (i + 1 < t.Count && t[i + 1].Text is "fn"),
        _ => false,
    };

    /// <summary>fn, struct, union, enum, trait, mod, type, const, static: the name follows the keyword.</summary>
    static RustItem Named(List<Token> t, ref int i, int end, int start, string kind, List<string> attributes, bool isPublic)
    {
        var name = t[i + 1];
        var j = i + 2;
        var statement = kind is "type" or "const" or "static";
        while (j < end && t[j].Text != ";" && !(t[j].Text == "{" && !statement))
        {
            j = t[j].Text is "(" or "[" || (statement && t[j].Text == "{") ? Matching(t, j) + 1 : j + 1;
        }
        if (j >= end || t[j].Text == ";")
        {
            i = Math.Min(j + 1, end);
            return new RustItem(kind, name.Text, name.Pos, t[start].Pos, t[i - 1].Pos, t[i - 1].Pos, attributes, isPublic, Join(t, start, i), []);
        }
        if (Containers.Contains(kind))
        {
            var header = Join(t, start, j);
            var close = Matching(t, j);
            var k = j + 1;
            var children = Items(t, ref k, close);
            i = close + 1;
            return new RustItem(kind, name.Text, name.Pos, t[start].Pos, t[close].Pos, t[j].Pos, attributes, isPublic, header, children);
        }
        var bodyEnd = Matching(t, j);
        i = bodyEnd + 1;
        if (kind is "struct" or "union" && i < end && t[i].Text == ";") i++;
        return new RustItem(kind, name.Text, name.Pos, t[start].Pos, t[bodyEnd].Pos, t[j].Pos, attributes, isPublic, Join(t, start, i), []);
    }

    /// <summary><c>impl&lt;G&gt; Trait&lt;A&gt; for Type&lt;B&gt; where ... { items }</c>, or an inherent impl.</summary>
    static RustItem Impl(List<Token> t, ref int i, int end, int start, List<string> attributes, bool isPublic)
    {
        var j = i + 1;
        if (j < end && t[j].Text == "<") j = Angle(t, j, end);
        var open = j;
        while (open < end && t[open].Text != "{" && t[open].Text != ";") open = t[open].Text is "(" or "[" ? Matching(t, open) + 1 : open + 1;
        var forAt = -1;
        for (int k = j, depth = 0; k < open && t[k].Text != "where"; k++)
        {
            depth += t[k].Text == "<" ? 1 : t[k].Text == ">" && t[k - 1].Text != "-" ? -1 : 0;
            if (depth == 0 && t[k].Text == "for" && k > j) forAt = k;
        }
        var selfStart = forAt >= 0 ? forAt + 1 : j;
        var self = LastSegment(t, selfStart, open);
        var trait = forAt >= 0 ? LastSegment(t, j, forAt) : null;
        if (open >= end || t[open].Text == ";")
        {
            i = Math.Min(open + 1, end);
            return new RustItem("impl", self?.Text ?? "", self?.Pos ?? t[start].Pos, t[start].Pos, t[i - 1].Pos, t[i - 1].Pos, attributes, isPublic, Join(t, start, i), [], trait?.Text, trait?.Pos ?? default, self?.Pos ?? default);
        }
        var close = Matching(t, open);
        var inner = open + 1;
        var children = Items(t, ref inner, close);
        i = close + 1;
        return new RustItem("impl", self?.Text ?? "", self?.Pos ?? t[start].Pos, t[start].Pos, t[close].Pos, t[open].Pos, attributes, isPublic,
            Join(t, start, open), children, trait?.Text, trait?.Pos ?? default, self?.Pos ?? default);
    }

    /// <summary>The last path segment's name of a type in [from, to): <c>Foo</c> in <c>&amp;crate::a::Foo&lt;T&gt;</c>.</summary>
    static Token? LastSegment(List<Token> t, int from, int to)
    {
        Token? last = null;
        for (int k = from, depth = 0; k < to && t[k].Text != "where"; k++)
        {
            if (t[k].Text == "<") depth++;
            else if (t[k].Text == ">" && t[k - 1].Text != "-") depth--;
            else if (depth == 0 && IsName(t[k]) && t[k].Text is not ("dyn" or "mut" or "const" or "unsafe" or "for")) last = t[k];
        }
        return last;
    }

    static int Angle(List<Token> t, int i, int end)
    {
        var depth = 0;
        for (; i < end; i++)
        {
            if (t[i].Text == "<") depth++;
            else if (t[i].Text == ">" && t[i - 1].Text != "-" && --depth == 0) return i + 1;
        }
        return end;
    }

    static RustItem Statement(List<Token> t, ref int i, int end, int start, string kind, string name, List<string> attributes, bool isPublic)
    {
        var j = i;
        if (kind == "extern" && j + 1 < end && t[j + 1].Text == "crate") kind = "use";
        while (j < end && t[j].Text != ";")
        {
            if (kind == "extern" && t[j].Text == "{") return Block(t, ref i, end, start, "extern", "", attributes, j);
            j = t[j].Text is "(" or "[" or "{" ? Matching(t, j) + 1 : j + 1;
        }
        i = Math.Min(j + 1, end);
        return new RustItem(kind, name, t[start].Pos, t[start].Pos, t[i - 1].Pos, t[i - 1].Pos, attributes, isPublic, Join(t, start, i), []);
    }

    /// <summary>An <c>extern "C" { ... }</c> block: foreign declarations, kept as children.</summary>
    static RustItem Block(List<Token> t, ref int i, int end, int start, string kind, string name, List<string> attributes, int? open = null)
    {
        var o = open ?? i;
        var close = Matching(t, o);
        var k = o + 1;
        var children = Items(t, ref k, close);
        i = close + 1;
        return new RustItem(kind, name, t[start].Pos, t[start].Pos, t[close].Pos, t[o].Pos, attributes, false, Join(t, start, o), children);
    }

    static RustItem MacroRules(List<Token> t, ref int i, int end, int start, List<string> attributes, bool isPublic)
    {
        var name = t[i + 2];
        var open = i + 3;
        var close = open < end ? Matching(t, open) : end - 1;
        i = close + 1;
        if (i < end && t[i].Text == ";") i++;
        return new RustItem("macro", name.Text, name.Pos, t[start].Pos, t[i - 1].Pos, t[open < end ? open : i - 1].Pos, attributes, isPublic, Join(t, start, i), []);
    }

    /// <summary>The index of the <c>!</c> when tokens from i are a macro invocation path (<c>a::b!</c>), else 0.</summary>
    static int MacroCall(List<Token> t, int i, int end)
    {
        var j = i;
        while (j + 2 < end && t[j + 1].Text == ":" && t[j + 2].Text == ":") j += 3;
        return j + 2 < end && t[j + 1].Text == "!" && t[j + 2].Text is "(" or "[" or "{" ? j + 1 : 0;
    }

    static RustItem Invocation(List<Token> t, ref int i, int end, int start, int bang, List<string> attributes)
    {
        var close = Matching(t, bang + 1);
        var name = t[bang - 1];
        i = close + 1;
        if (i < end && t[i].Text == ";") i++;
        return new RustItem("macro call", name.Text, name.Pos, t[start].Pos, t[i - 1].Pos, t[bang + 1].Pos, attributes, false, Join(t, start, i), []);
    }

    /// <summary>The index of the bracket closing the one at <paramref name="open"/>; the last token if unbalanced.</summary>
    static int Matching(List<Token> t, int open)
    {
        var depth = 0;
        for (var k = open; k < t.Count; k++)
        {
            if (t[k].IsLiteral) continue;
            switch (t[k].Text)
            {
                case "(" or "[" or "{": depth++; break;
                case ")" or "]" or "}" when --depth == 0: return k;
            }
        }
        return t.Count - 1;
    }

    static string Join(List<Token> t, int from, int to)
    {
        var text = new StringBuilder();
        for (var k = from; k < to && k < t.Count; k++)
        {
            if (k > from) text.Append(' ');
            text.Append(t[k].Text);
        }
        return text.ToString();
    }
}
