using TraceRoute.Changes;

namespace TraceRoute.Tests;

public class UnifiedDiffTests
{
    const string Before = "a\nb\nc\nd\ne\n";
    const string After = "a\nB\nc\nd\ne\nf\n";

    const string Diff = """
        diff --git a/src/Thing.cs b/src/Thing.cs
        index 1111111..2222222 100644
        --- a/src/Thing.cs
        +++ b/src/Thing.cs
        @@ -1,3 +1,3 @@
         a
        -b
        +B
         c
        @@ -5 +5,2 @@
         e
        +f

        """;

    [Fact]
    public void Parse_ReadsPathsBlobsAndHunks()
    {
        var patch = Assert.Single(UnifiedDiff.Parse(Diff));

        Assert.Equal("src/Thing.cs", patch.OldPath);
        Assert.Equal("src/Thing.cs", patch.NewPath);
        Assert.Equal("1111111", patch.OldBlob);
        Assert.Equal("2222222", patch.NewBlob);
        Assert.Equal(2, patch.Hunks.Count);
        Assert.Equal(new Hunk(5, 1, 5, 2, [new(' ', "e"), new('+', "f")]).Lines, patch.Hunks[1].Lines);
    }

    [Fact]
    public void Apply_Forward_ProducesNewSide() =>
        Assert.Equal(After, UnifiedDiff.Apply(Before, UnifiedDiff.Parse(Diff)[0]));

    [Fact]
    public void Apply_Reverse_ProducesOldSide() =>
        Assert.Equal(Before, UnifiedDiff.Apply(After, UnifiedDiff.Parse(Diff)[0], reverse: true));

    [Fact]
    public void Apply_ReturnsNull_WhenSourceDoesNotMatch() =>
        Assert.Null(UnifiedDiff.Apply("x\ny\nz\n", UnifiedDiff.Parse(Diff)[0]));

    [Fact]
    public void Parse_NewAndDeletedFiles_HaveNullOtherSide()
    {
        var patches = UnifiedDiff.Parse("""
            diff --git a/New.cs b/New.cs
            new file mode 100644
            index 0000000..abc1234
            --- /dev/null
            +++ b/New.cs
            @@ -0,0 +1,2 @@
            +class New
            +{}
            diff --git a/Old.cs b/Old.cs
            deleted file mode 100644
            index abc1234..0000000
            --- a/Old.cs
            +++ /dev/null
            @@ -1 +0,0 @@
            -class Old {}

            """);

        Assert.Collection(patches,
            added =>
            {
                Assert.Null(added.OldPath);
                Assert.Equal("New.cs", added.NewPath);
                Assert.Null(added.OldBlob);
                Assert.Equal("class New\n{}\n", UnifiedDiff.Apply("", added));
            },
            deleted =>
            {
                Assert.Equal("Old.cs", deleted.OldPath);
                Assert.Null(deleted.NewPath);
                Assert.Equal("class Old {}\n", UnifiedDiff.Apply("", deleted, reverse: true));
            });
    }

    [Fact]
    public void Parse_HeaderOnlyRename_UsesRenameLines()
    {
        var patch = Assert.Single(UnifiedDiff.Parse("""
            diff --git a/From.cs b/To.cs
            similarity index 100%
            rename from From.cs
            rename to To.cs

            """));

        Assert.Equal("From.cs", patch.OldPath);
        Assert.Equal("To.cs", patch.NewPath);
        Assert.Empty(patch.Hunks);
    }

    [Fact]
    public void Parse_HunkLineThatLooksLikeAFileHeader_StaysInTheHunk()
    {
        var patch = Assert.Single(UnifiedDiff.Parse("""
            --- a/x.txt
            +++ b/x.txt
            @@ -1,2 +1,1 @@
            --- not a header
             ++ also not

            """));

        Assert.Equal([new('-', "-- not a header"), new(' ', "++ also not")], patch.Hunks[0].Lines);
    }
}
