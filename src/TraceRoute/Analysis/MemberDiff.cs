using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace TraceRoute.Analysis;

public enum ChangeKind { Added, Removed, Modified }

/// <param name="Display">"Class.Member", nested types dotted, constructors as "Class..ctor".</param>
/// <param name="OldNode">The member's declaration on the base side, if it exists there.</param>
/// <param name="NewNode">The member's declaration on the head side, if it exists there.</param>
public sealed record MemberChange(ChangeKind Kind, string Display, SyntaxNode? OldNode, SyntaxNode? NewNode);

/// <summary>
/// Diffs two versions of a file member by member. Members are matched by containing type and signature and
/// compared structurally, so whitespace and comment edits don't count as changes.
/// </summary>
public static partial class MemberDiff
{
    /// <summary>
    /// The statements one side of a method body has and the other doesn't, each with the model that binds it:
    /// added ones in <paramref name="model"/>, removed ones speculatively after the new body's last statement, where its
    /// locals are in scope. Null when either body is an expression or the removed statements can't be bound.
    /// </summary>
    public static List<(StatementSyntax Statement, SemanticModel Model)>? ChangedStatements(SyntaxNode? old, SyntaxNode? @new, SemanticModel model)
    {
        if (old is not BaseMethodDeclarationSyntax { Body: { } before } || @new is not BaseMethodDeclarationSyntax { Body: { } after })
        {
            return null;
        }
        var added = Without(after.Statements, before.Statements).Select(s => (s, model));
        var removed = SyntaxFactory.Block(Without(before.Statements, after.Statements));
        if (removed.Statements.Count == 0)
        {
            return [.. added];
        }
        return after.Statements.LastOrDefault() is { } last && model.TryGetSpeculativeSemanticModel(last.Span.End, removed, out var speculative)
            ? [.. added, .. removed.Statements.Select(s => (s, speculative))]
            : null;

        // A multiset difference, compared by tokens so comments and layout don't count.
        static List<StatementSyntax> Without(SyntaxList<StatementSyntax> statements, SyntaxList<StatementSyntax> other)
        {
            var remaining = other.Select(Tokens).ToList();
            return [.. statements.Where(s => !remaining.Remove(Tokens(s)))];
        }

        static string Tokens(StatementSyntax statement) => string.Join(" ", statement.DescendantTokens().Select(t => t.Text));
    }

    /// <param name="models">
    /// Both sides' semantic models, for a file whose <see cref="Scope"/> changed: then a member with the same text whose
    /// names bind to other symbols is modified too. Swapping one using can move every <c>IFeatureService</c> in the file
    /// to another type (#8510).
    /// </param>
    public static IReadOnlyList<MemberChange> Compare(SyntaxNode? oldRoot, SyntaxNode? newRoot, (SemanticModel Old, SemanticModel New)? models = null)
    {
        var before = Index(oldRoot);
        var after = Index(newRoot);
        var changes = new List<MemberChange>();

        foreach (var key in before.Keys.Union(after.Keys).Order(StringComparer.Ordinal))
        {
            before.TryGetValue(key, out var old);
            after.TryGetValue(key, out var @new);
            ChangeKind? kind = (old, @new) switch
            {
                // Whole types appearing or disappearing are reported through their members.
                (null, { IsDeclaration: false }) => ChangeKind.Added,
                ({ IsDeclaration: false }, null) => ChangeKind.Removed,
                ({ } o, { } n) when !Equivalent(o.Compared, n.Compared)
                    || models is var (oldModel, newModel) && !Bindings(oldModel, o).SequenceEqual(Bindings(newModel, n)) => ChangeKind.Modified,
                _ => null,
            };
            if (kind is { } k)
            {
                var member = (@new ?? old)!;
                changes.Add(new MemberChange(k, member.Display, old?.Declaration, @new?.Declaration));
            }
        }
        return changes;
    }

    sealed record Member(string Display, SyntaxNode Declaration, IReadOnlyList<SyntaxNode> Compared, bool IsDeclaration = false);

    /// <summary>The file's using directives, extern aliases and namespace names, in order: what its names bind through.</summary>
    public static IReadOnlyList<string> Scope(SyntaxNode? root) =>
    [
        .. root?.DescendantNodes(n => n is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax)
            .Where(n => n is UsingDirectiveSyntax or ExternAliasDirectiveSyntax or BaseNamespaceDeclarationSyntax)
            .Select(n => n is BaseNamespaceDeclarationSyntax ns ? $"namespace {ns.Name}" : Squash(n)) ?? [],
    ];

    /// <summary>What each name in the member binds to, in order. A type's own declaration leaves its members out.</summary>
    static IEnumerable<string?> Bindings(SemanticModel model, Member member) =>
        (member.IsDeclaration ? [member.Declaration] : member.Compared)
            .SelectMany(node => node.DescendantNodesAndSelf(n => n == node || n is not MemberDeclarationSyntax))
            .OfType<SimpleNameSyntax>()
            .Select(name => model.GetSymbolInfo(name).Symbol is { } symbol ? SymbolIdentity.Key(symbol) : null);

    static Dictionary<string, Member> Index(SyntaxNode? root)
    {
        var members = new Dictionary<string, Member>(StringComparer.Ordinal);
        if (root is null)
        {
            return members;
        }

        void Add(string key, Member member)
        {
            var unique = key;
            for (var n = 2; !members.TryAdd(unique, member); n++)
            {
                unique = $"{key}#{n}"; // partial method halves and other same-signature declarations
            }
        }

        foreach (var node in root.DescendantNodes().OfType<MemberDeclarationSyntax>())
        {
            var (key, display) = Container(node);
            if (node is BaseFieldDeclarationSyntax field)
            {
                foreach (var variable in field.Declaration.Variables)
                {
                    Add(Join(key, variable.Identifier.Text), new(Join(display, variable.Identifier.Text), variable, [field]));
                }
            }
            else if (node is BaseTypeDeclarationSyntax type)
            {
                Add($"{Join(key, KeyName(type))}::declaration", new(Join(display, type.Identifier.Text), type, [WithoutMembers(type)], IsDeclaration: true));
            }
            else if (Signature(node) is var (signature, name))
            {
                Add(Join(key, signature), new(Join(display, name), node, [node]));
            }
        }

        var topLevel = root.ChildNodes().OfType<GlobalStatementSyntax>().ToList<SyntaxNode>();
        if (topLevel.Count > 0)
        {
            Add("<top-level statements>", new("Program.<Main>$", topLevel[0], topLevel));
        }
        return members;
    }

    /// <summary>A member's key within its type (overloads differ by parameters) and its display name; null for non-members.</summary>
    static (string Key, string Name)? Signature(MemberDeclarationSyntax node) => node switch
    {
        MethodDeclarationSyntax m => ($"{m.ExplicitInterfaceSpecifier}{m.Identifier}`{m.Arity}({Parameters(m.ParameterList)})", m.Identifier.Text),
        ConstructorDeclarationSyntax c when c.Modifiers.Any(SyntaxKind.StaticKeyword) => ($".cctor({Parameters(c.ParameterList)})", ".cctor"),
        ConstructorDeclarationSyntax c => ($".ctor({Parameters(c.ParameterList)})", ".ctor"),
        DestructorDeclarationSyntax => ("Finalize", "Finalize"),
        PropertyDeclarationSyntax p => ($"{p.ExplicitInterfaceSpecifier}{p.Identifier}", p.Identifier.Text),
        EventDeclarationSyntax e => ($"{e.ExplicitInterfaceSpecifier}{e.Identifier}", e.Identifier.Text),
        IndexerDeclarationSyntax i => ($"{i.ExplicitInterfaceSpecifier}this[{Parameters(i.ParameterList)}]", "this[]"),
        OperatorDeclarationSyntax o => ($"operator {o.OperatorToken.Text}({Parameters(o.ParameterList)})", $"operator {o.OperatorToken.Text}"),
        ConversionOperatorDeclarationSyntax c =>
            ($"{c.ImplicitOrExplicitKeyword.Text} operator {Squash(c.Type)}({Parameters(c.ParameterList)})", $"{c.ImplicitOrExplicitKeyword.Text} operator {c.Type}"),
        EnumMemberDeclarationSyntax e => (e.Identifier.Text, e.Identifier.Text),
        DelegateDeclarationSyntax d => (d.Identifier.Text, d.Identifier.Text),
        _ => null,
    };

    static (string Key, string Display) Container(SyntaxNode node)
    {
        var types = node.Ancestors().OfType<BaseTypeDeclarationSyntax>().Reverse().ToList();
        return (string.Join('.', types.Select(KeyName)), string.Join('.', types.Select(t => t.Identifier.Text)));
    }

    static string KeyName(BaseTypeDeclarationSyntax type) =>
        type is TypeDeclarationSyntax { TypeParameterList: { } tp } ? $"{type.Identifier.Text}`{tp.Parameters.Count}" : type.Identifier.Text;

    static SyntaxNode WithoutMembers(BaseTypeDeclarationSyntax type) => type switch
    {
        TypeDeclarationSyntax t => t.WithMembers(default),
        EnumDeclarationSyntax e => e.WithMembers(default),
        _ => type,
    };

    static string Parameters(BaseParameterListSyntax? list) =>
        list is null ? "" : string.Join(",", list.Parameters.Select(p => $"{p.Modifiers}{Squash(p.Type)}"));

    static string Squash(SyntaxNode? node) => node is null ? "" : Whitespace().Replace(node.ToString(), "");

    static string Join(string prefix, string name) => prefix.Length == 0 ? name : $"{prefix}.{name}";

    static bool Equivalent(IReadOnlyList<SyntaxNode> a, IReadOnlyList<SyntaxNode> b) =>
        a.Count == b.Count && a.Zip(b).All(pair => pair.First.IsEquivalentTo(pair.Second, topLevel: false));

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
