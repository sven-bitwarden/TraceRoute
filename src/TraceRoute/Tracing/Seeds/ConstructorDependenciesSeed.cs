using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using TraceRoute.Analysis;

namespace TraceRoute.Tracing.Seeds;

/// <summary>A constructor change that only adds, removes or swaps injected dependencies reaches nothing by itself.</summary>
public sealed class ConstructorDependenciesSeed : MemberSeed
{
    public override string Description => "A constructor change that only changes the dependencies it stores reaches nothing: DI validation catches a broken registration.";

    protected override bool Applies(ChangeContext change) => OnlyChangesDependencies(change.Change);

    public override Task<SeedResult?> RunAsync(ChangeContext change, CancellationToken ct) =>
        Task.FromResult<SeedResult?>(Ignored("only stores injected dependencies: DI validation catches a broken registration"));

    /// <summary>
    /// Whether a change only adds, removes or renames the dependencies a constructor stores: an explicit constructor
    /// that only assigns its parameters (<c>?? throw</c> allowed) and passes them to <c>base</c>/<c>this</c>, a class's
    /// primary constructor parameters, or a private field holding one. What uses a new dependency changed too, and DI
    /// validation (<c>ValidateOnBuild</c>) catches a broken registration, so the change itself reaches nothing. A
    /// parameter on both sides must keep its type and where it's stored. Records are left out: their parameters are data.
    /// </summary>
    static bool OnlyChangesDependencies(MemberChange change) => (change.OldNode, change.NewNode) switch
    {
        (ConstructorDeclarationSyntax or null, ConstructorDeclarationSyntax or null) =>
            Stores(change.OldNode) is { } old && Stores(change.NewNode) is { } @new && (change.OldNode is not null || @new.Count > 0) && Agree(old, @new),
        (ClassDeclarationSyntax or StructDeclarationSyntax, ClassDeclarationSyntax or StructDeclarationSyntax) =>
            !SyntaxFactory.AreEquivalent(((TypeDeclarationSyntax)change.OldNode).ParameterList, ((TypeDeclarationSyntax)change.NewNode).ParameterList) // not just names binding elsewhere
            && WithoutParameters((TypeDeclarationSyntax)change.OldNode).IsEquivalentTo(WithoutParameters((TypeDeclarationSyntax)change.NewNode))
            && Agree(Parameters((TypeDeclarationSyntax)change.OldNode), Parameters((TypeDeclarationSyntax)change.NewNode)),
        (VariableDeclaratorSyntax, null) or (null, VariableDeclaratorSyntax) => HoldsADependency((VariableDeclaratorSyntax)(change.OldNode ?? change.NewNode)!),
        _ => false,
    };

    /// <summary>A private field without attributes that's unset or set to a primary constructor parameter: no serializer sees it.</summary>
    static bool HoldsADependency(VariableDeclaratorSyntax field) =>
        field is { Initializer: null or { Value: IdentifierNameSyntax }, Parent.Parent: FieldDeclarationSyntax { AttributeLists.Count: 0 } declaration }
        && !declaration.Modifiers.Any(m => m.IsKind(SyntaxKind.PublicKeyword) || m.IsKind(SyntaxKind.ProtectedKeyword) || m.IsKind(SyntaxKind.InternalKeyword));

    /// <summary>
    /// Each parameter's type and where the constructor stores it; null when it does anything else, or carries an
    /// attribute (<c>[JsonConstructor]</c>: a serializer calls it, #7845).
    /// </summary>
    static Dictionary<string, string>? Stores(SyntaxNode? node)
    {
        if (node is not ConstructorDeclarationSyntax constructor)
        {
            return node is null ? [] : null;
        }
        if (constructor.Modifiers.Any(SyntaxKind.StaticKeyword) || constructor.AttributeLists.Count > 0)
        {
            return null;
        }
        var stores = constructor.ParameterList.Parameters.ToDictionary(p => p.Identifier.ValueText, p => new List<string> { $"{p.Type}" });
        var passed = constructor.Initializer?.ArgumentList.Arguments.Select((argument, i) => ($"{constructor.Initializer.ThisOrBaseKeyword.Text}#{i}", argument.Expression)) ?? [];
        var body = constructor.ExpressionBody is { } arrow ? [arrow.Expression] : constructor.Body?.Statements.Select(s => (s as ExpressionStatementSyntax)?.Expression) ?? [];
        foreach (var expression in body)
        {
            if (expression is not AssignmentExpressionSyntax { RawKind: (int)SyntaxKind.SimpleAssignmentExpression } assignment)
            {
                return null;
            }
            passed = passed.Append((assignment.Left.ToString().Replace("this.", ""), assignment.Right));
        }
        foreach (var (target, value) in passed)
        {
            var stored = value is BinaryExpressionSyntax { RawKind: (int)SyntaxKind.CoalesceExpression, Right: ThrowExpressionSyntax } guard ? guard.Left : value;
            if (stored is not IdentifierNameSyntax name || !stores.TryGetValue(name.Identifier.ValueText, out var targets))
            {
                return null;
            }
            targets.Add(target);
        }
        return stores.ToDictionary(p => p.Key, p => string.Join(",", p.Value.Order(StringComparer.Ordinal)));
    }

    static Dictionary<string, string> Parameters(TypeDeclarationSyntax type) =>
        type.ParameterList?.Parameters.ToDictionary(p => p.Identifier.ValueText, p => $"{p.Type}") ?? [];

    static SyntaxNode WithoutParameters(TypeDeclarationSyntax type) => type.WithParameterList(null).WithMembers(default);

    /// <summary>Whether the parameters both sides have keep their type and where they're stored.</summary>
    static bool Agree(Dictionary<string, string> old, Dictionary<string, string> @new) =>
        old.Keys.Intersect(@new.Keys).All(name => old[name] == @new[name]);
}
