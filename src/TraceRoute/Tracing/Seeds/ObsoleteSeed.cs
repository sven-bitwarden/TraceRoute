using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using TraceRoute.Analysis;

namespace TraceRoute.Tracing.Seeds;

/// <summary>
/// A change that only adds, removes or edits <c>[Obsolete]</c> reaches nothing: the attribute only changes compiler
/// warnings (#7868 deprecated the base <c>ResponseModel</c>, which reached 360 routes through every response model).
/// </summary>
public sealed class ObsoleteSeed : MemberSeed
{
    public override string Description => "A change that only adds, removes or edits [Obsolete] reaches nothing: it only changes compiler warnings.";

    protected override bool Applies(ChangeContext change) =>
        change.Change is { OldNode: { } old, NewNode: { } @new }
        && !Compared(old).IsEquivalentTo(Compared(@new), topLevel: false)
        && WithoutObsolete(Compared(old)).IsEquivalentTo(WithoutObsolete(Compared(@new)), topLevel: false)
        && MemberDiff.Scope(old.SyntaxTree.GetRoot()).SequenceEqual(MemberDiff.Scope(@new.SyntaxTree.GetRoot())); // names bind as before

    public override Task<SeedResult?> RunAsync(ChangeContext change, CancellationToken ct) =>
        Task.FromResult<SeedResult?>(Ignored("only changes [Obsolete], which only changes compiler warnings"));

    /// <summary>What <see cref="MemberDiff"/> compares: a type's declaration without its members, a field's whole declaration.</summary>
    static SyntaxNode Compared(SyntaxNode node) => node switch
    {
        TypeDeclarationSyntax type => type.WithMembers(default),
        EnumDeclarationSyntax type => type.WithMembers(default),
        VariableDeclaratorSyntax { Parent.Parent: BaseFieldDeclarationSyntax field } => field,
        _ => node,
    };

    static SyntaxNode WithoutObsolete(SyntaxNode node)
    {
        var obsolete = node.DescendantNodesAndSelf(n => n is not BlockSyntax).OfType<AttributeSyntax>()
            .Where(a => a.Name.ToString().Split('.')[^1] is "Obsolete" or "ObsoleteAttribute")
            .Select(a => a.Parent is AttributeListSyntax { Attributes.Count: 1 } list ? (SyntaxNode)list : a);
        return node.RemoveNodes(obsolete, SyntaxRemoveOptions.KeepNoTrivia)!;
    }
}
