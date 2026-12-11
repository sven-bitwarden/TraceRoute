using TraceRoute.Changes;

namespace TraceRoute.Tests;

/// <summary>Drives a throwaway git repository, so these need git on PATH.</summary>
public sealed class ChangeSetTests : IDisposable
{
    readonly string _repo = Directory.CreateTempSubdirectory("traceroute-").FullName;
    readonly Git _git;

    public ChangeSetTests()
    {
        _git = new Git(_repo);
        _git.Run("init", "-q", "-b", "main");
    }

    public void Dispose() => Directory.Delete(_repo, recursive: true);

    string Commit(string message)
    {
        _git.Run("add", "-A");
        _git.Run("-c", "user.name=test", "-c", "user.email=test@example.com", "-c", "commit.gpgsign=false", "commit", "-q", "-m", message);
        return _git.Run("rev-parse", "HEAD").Trim();
    }

    void Write(string path, string text)
    {
        var full = Path.Combine(_repo, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    [Fact]
    public void FromCommits_ReadsBothSides_WithoutABom_AndSkipsNonCSharp_AndTestProjectFiles()
    {
        Write("src/A.cs", "\uFEFFclass A { }\n");
        Write("README.md", "one\n");
        Write("test/A.Test/A.Test.csproj", "<Project />\n");
        var first = Commit("first");
        Write("src/A.cs", "class A { void M() { } }\n");
        Write("src/B.cs", "class B { }\n");
        Write("README.md", "two\n");
        Write("test/A.Test/A.Test.csproj", "<Project Sdk=\"x\" />\n");
        var second = Commit("second");

        var changes = ChangeSet.FromCommits(first, second, _git);

        Assert.Equal(2, changes.Files.Count);
        var file = changes.Files.Single(f => f.OldPath == "src/A.cs");
        Assert.Equal(("class A { }\n", "class A { void M() { } }\n"), (file.OldText, file.NewText));
        var added = changes.Files.Single(f => f.NewPath == "src/B.cs");
        Assert.Equal((null, "class B { }\n"), (added.OldText, added.NewText));
        Assert.Equal(["README.md", "test/A.Test/A.Test.csproj"], changes.Others.Order()); // a test project's file is test code, not a build file to trace
        Assert.Empty(changes.HeadOverlay); // the working tree already is the head commit
        Assert.Equal([new FileVersion("src/A.cs", "class A { }\n"), new FileVersion("src/B.cs", null)], changes.BaseOverlay);
    }

    [Fact]
    public void FromDiff_UsesBlobs_WhenTheRepoHasThem()
    {
        Write("A.cs", "class A { }\n");
        Commit("first");
        Write("A.cs", "class A { int X; }\n");
        var diff = _git.Run("diff");
        _git.Run("checkout", "--", "A.cs"); // working tree back on the old side; the blobs still answer

        var file = Assert.Single(ChangeSet.FromDiff(diff, _git, _repo).Files);

        Assert.Equal(("class A { }\n", "class A { int X; }\n"), (file.OldText, file.NewText));
    }

    [Fact]
    public void FromDiff_WithoutBlobs_ReplaysAgainstTheWorkingTree()
    {
        Write("A.cs", "class A\n{\n}\n");
        Commit("first");
        const string diff = """
            --- a/A.cs
            +++ b/A.cs
            @@ -1,3 +1,4 @@
             class A
             {
            +    int X;
             }

            """;

        var file = Assert.Single(ChangeSet.FromDiff(diff, _git, _repo).Files);

        Assert.Equal(("class A\n{\n}\n", "class A\n{\n    int X;\n}\n"), (file.OldText, file.NewText));
    }

    [Theory]
    [InlineData("README.md", "documentation")]
    [InlineData("docs/notes.txt", "documentation")]
    [InlineData(".github/workflows/build.yml", "repository tooling")]
    [InlineData(".github/CODEOWNERS", "repository tooling")]
    [InlineData("dev/secrets.json.example", "an example for developers to copy")]
    [InlineData(".claude/skills/data/evals.json", "repository tooling")]
    [InlineData(".gitignore", "repository tooling")]
    [InlineData("test/Api.Test/packages.lock.json", "test code")]
    [InlineData("bitwarden-server.slnx", "solution file")]
    [InlineData("src/Core/MailTemplates/Mjml/emails/invite.mjml", "mail template source (the .hbs built from it ships)")]
    [InlineData("src/Core/MailTemplates/Handlebars/Invite.html.hbs", null)]
    [InlineData("src/Api/appsettings.json", null)]
    [InlineData("src/Api/Api.csproj", null)]
    [InlineData("src/Admin/Views/Home/Index.cshtml", null)]
    public void NotShipped_OnlyCoversWhatCantChangeTheServer(string path, string? reason) =>
        Assert.Equal(reason, ChangeSet.NotShipped(path));
}
