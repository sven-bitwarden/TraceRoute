namespace TraceRoute.Tests;

public class OptionsTests
{
    [Fact]
    public void Json_TakesAFileOrStdout()
    {
        Assert.Equal("out.json", Options.Parse(["--json", "out.json", "main"])!.JsonPath);
        Assert.Equal("-", Options.Parse(["main", "HEAD", "--json", "-"])!.JsonPath);
        Assert.Null(Options.Parse(["main"])!.JsonPath);
        Assert.Throws<ArgumentException>(() => Options.Parse(["main", "--json"]));
    }

    [Fact]
    public void AllRoutes_NeedsNoCommits()
    {
        var options = Options.Parse(["--all-routes", "--repo", "/tmp"])!;

        Assert.True(options.AllRoutes);
        Assert.Equal("HEAD", options.HeadRef);
        Assert.False(Options.Parse(["main"])!.AllRoutes);
    }

    [Fact]
    public void Without_TakesRuleNames_CommaSeparated_AnyCase()
    {
        var without = Options.Parse(["main", "--without", "serializer, ParameterNarrowing"])!.Without;

        Assert.Equal("Serializer, ParameterNarrowing", without.ToString());
        Assert.Equal(0UL, Options.Parse(["main"])!.Without.Bits);
        Assert.Throws<ArgumentException>(() => Options.Parse(["main", "--without", "Telepathy"]));
    }

    [Fact]
    public void ShowFilteredOut_IsOffUnlessAsked()
    {
        Assert.False(Options.Parse(["main"])!.ShowFilteredOut);
        Assert.True(Options.Parse(["main", "--show-filtered-out"])!.ShowFilteredOut);
    }
}
