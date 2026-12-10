using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using TraceRoute.Analysis;
using TraceRoute.Endpoints;

namespace TraceRoute.Tests;

public class MemberDiffTests
{
    static SyntaxNode Root(string source) =>
        CSharpSyntaxTree.ParseText(source, cancellationToken: TestContext.Current.CancellationToken).GetRoot(TestContext.Current.CancellationToken);

    static IReadOnlyList<(ChangeKind Kind, string Display)> Diff(string before, string after) =>
        [.. MemberDiff.Compare(Root(before), Root(after)).Select(c => (c.Kind, c.Display))];

    [Fact]
    public void WhitespaceAndComments_AreNotChanges() =>
        Assert.Empty(Diff(
            "class C { int M() { return 1; } }",
            """
            class C
            {
                // explains M
                int M()
                {
                    return 1; /* still one */
                }
            }
            """));

    [Fact]
    public void BodyEdit_IsModified() =>
        Assert.Equal([(ChangeKind.Modified, "C.M")], Diff("class C { int M() => 1; }", "class C { int M() => 2; }"));

    [Fact]
    public void Overloads_AreTrackedSeparately() =>
        Assert.Equal(
            [(ChangeKind.Modified, "C.M")],
            Diff("class C { void M() {} void M(int x) {} }", "class C { void M() {} void M(int x) { x++; } }"));

    [Fact]
    public void ChangingParameters_IsRemovePlusAdd() =>
        Assert.Equal(
            [(ChangeKind.Removed, "C.M"), (ChangeKind.Added, "C.M")],
            Diff("class C { void M(int x) {} }", "class C { void M(long x) {} }"));

    [Fact]
    public void NestedTypesAndConstructors_UseDottedDisplay() =>
        Assert.Equal(
            [(ChangeKind.Modified, "Outer.Inner..ctor")],
            Diff("class Outer { class Inner { Inner() {} } }", "class Outer { class Inner { Inner() { _ = 1; } } }"));

    [Fact]
    public void FieldInitializer_IsModified() =>
        Assert.Equal([(ChangeKind.Modified, "C.Limit")], Diff("class C { int Limit = 1; }", "class C { int Limit = 2; }"));

    [Fact]
    public void TypeAttributeChange_IsADeclarationChange()
    {
        var change = Assert.Single(MemberDiff.Compare(
            Root("""[Route("a")] class FooController { void M() {} }"""),
            Root("""[Route("b")] class FooController { void M() {} }""")));

        Assert.IsAssignableFrom<Microsoft.CodeAnalysis.CSharp.Syntax.BaseTypeDeclarationSyntax>(change.NewNode);
        Assert.Equal("FooController", change.Display);
    }

    [Fact]
    public void MemberEdit_DoesNotMarkTheTypeDeclarationChanged() =>
        Assert.DoesNotContain(Diff("class C { int M() => 1; }", "class C { int M() => 2; }"), c => c.Display == "C");

    [Fact]
    public void AddedType_ReportsItsMembersOnly() =>
        Assert.Equal([(ChangeKind.Added, "D.M")], Diff("class C {}", "class C {} class D { void M() {} }"));

    [Fact]
    public void TopLevelStatements_AreOneMember() =>
        Assert.Equal([(ChangeKind.Modified, "Program.<Main>$")], Diff("var x = 1;\nSystem.Console.WriteLine(x);", "var x = 2;\nSystem.Console.WriteLine(x);"));

    [Fact]
    public void DeletedFile_RemovesEveryMember()
    {
        var changes = MemberDiff.Compare(Root("class C { void A() {} int B => 1; }"), null);
        Assert.Equal(["C.A", "C.B"], changes.Select(c => c.Display).Order());
        Assert.All(changes, c => Assert.Equal(ChangeKind.Removed, c.Kind));
    }
}
