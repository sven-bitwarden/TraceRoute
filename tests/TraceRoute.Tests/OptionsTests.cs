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
}
