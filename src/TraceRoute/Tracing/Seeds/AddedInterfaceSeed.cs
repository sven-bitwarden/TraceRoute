using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using TraceRoute.Analysis;

namespace TraceRoute.Tracing.Seeds;

/// <summary>Only adding interfaces to a type changes what calls through them reach, nothing else: it starts from their members.</summary>
public sealed class AddedInterfaceSeed : MemberSeed
{
    public override string Description => "A type that only adds interfaces reaches what calls them.";

    public override IReadOnlyCollection<Type> Dependencies => [typeof(AttributeDeclarationSeed)];

    protected override bool Applies(ChangeContext change) => change.Declared is INamedTypeSymbol;

    public override Task<SeedResult?> RunAsync(ChangeContext change, CancellationToken ct) =>
        Task.FromResult(AddedInterfaces(change.Change, change.Model!) is { Count: > 0 } added ? Starts(added.SelectMany(Symbols.CalledOn)) : null);

    /// <summary>
    /// The interfaces a type declaration change adds to the base list, when that's all it changes; otherwise null.
    /// </summary>
    static List<INamedTypeSymbol>? AddedInterfaces(MemberChange change, SemanticModel model)
    {
        if (change is not { OldNode: TypeDeclarationSyntax old, NewNode: TypeDeclarationSyntax @new }
            || !SyntaxFactory.AreEquivalent(old.WithMembers(default).WithBaseList(null), @new.WithMembers(default).WithBaseList(null)))
        {
            return null;
        }
        var before = BaseNames(old);
        if (@new.BaseList is not { } baseList || !before.IsSubsetOf(BaseNames(@new)))
        {
            return null;
        }
        var added = baseList.Types.Where(t => !before.Contains(t.Type.ToString())).Select(t => model.GetTypeInfo(t.Type).Type).ToList();
        return added.All(t => t is INamedTypeSymbol { TypeKind: TypeKind.Interface }) ? [.. added.Cast<INamedTypeSymbol>()] : null;

        static HashSet<string> BaseNames(TypeDeclarationSyntax type) => type.BaseList?.Types.Select(t => t.Type.ToString()).ToHashSet() ?? [];
    }
}
