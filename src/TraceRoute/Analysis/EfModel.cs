using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace TraceRoute.Analysis;

/// <summary>
/// EF Core model configuration: <c>DbContext.OnModelCreating</c> and <c>IEntityTypeConfiguration&lt;T&gt;.Configure</c>.
/// Each statement maps the entities it names, which matters to the code that queries or saves them, not to everything
/// that uses the context. An index only matters to the migrations generated from it.
/// </summary>
public static class EfModel
{
    public static bool IsConfiguration(ISymbol member) =>
        member is IMethodSymbol { Name: "OnModelCreating" or "Configure" }
        && Symbols.Contracts(member).Any(c => c.ContainingType is { Name: "DbContext" or "IEntityTypeConfiguration" } type
                                              && type.ContainingNamespace.ToDisplayString() == "Microsoft.EntityFrameworkCore");

    /// <summary>The statement of a method body that <paramref name="node"/> is in; null in an expression body.</summary>
    public static StatementSyntax? StatementOf(SyntaxNode node) =>
        node.AncestorsAndSelf().OfType<StatementSyntax>().LastOrDefault(s => s.Parent is BlockSyntax { Parent: BaseMethodDeclarationSyntax });

    /// <summary>
    /// The statements one side of a configuration method has and the other doesn't, each with the model that binds it:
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

    /// <summary>Whether the statement only declares an index: <c>entity.HasIndex(...)...</c>.</summary>
    public static bool OnlyIndexes(StatementSyntax statement) =>
        FirstCall(statement)?.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "HasIndex" };

    /// <summary>The property a statement only configures: <c>U.Name</c> in <c>entity.Property(u => u.Name)...</c>.</summary>
    public static ISymbol? OnlyProperty(StatementSyntax statement, SemanticModel model) =>
        FirstCall(statement) is
        {
            Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Property" },
            ArgumentList.Arguments: [{ Expression: SimpleLambdaExpressionSyntax { ExpressionBody: MemberAccessExpressionSyntax property } }],
        }
            ? model.GetSymbolInfo(property).Symbol
            : null;

    /// <summary>The chain's first call on a builder: <c>entity.HasIndex(...)</c> in <c>entity.HasIndex(...).IsUnique();</c>.</summary>
    static InvocationExpressionSyntax? FirstCall(StatementSyntax statement) =>
        statement is ExpressionStatementSyntax { Expression: var expression } ? FirstCall(expression) : null;

    static InvocationExpressionSyntax? FirstCall(ExpressionSyntax expression) => expression switch
    {
        InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax } } call => call,
        InvocationExpressionSyntax call => FirstCall(call.Expression),
        MemberAccessExpressionSyntax access => FirstCall(access.Expression),
        _ => null,
    };

    /// <summary>The types a statement's expressions have, type arguments included: the entities it maps are among them.</summary>
    public static List<ITypeSymbol> TypesIn(StatementSyntax statement, SemanticModel model) =>
        [.. statement.DescendantNodes().OfType<ExpressionSyntax>()
            .Select(e => model.GetTypeInfo(e).Type)
            .OfType<ITypeSymbol>()
            .SelectMany(WithArguments)
            .Distinct<ITypeSymbol>(SymbolEqualityComparer.Default)];

    static IEnumerable<ITypeSymbol> WithArguments(ITypeSymbol type) =>
        type is INamedTypeSymbol { TypeArguments: var arguments } ? arguments.SelectMany(WithArguments).Prepend(type) : [type];
}
