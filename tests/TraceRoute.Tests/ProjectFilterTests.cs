using TraceRoute.Analysis;

namespace TraceRoute.Tests;

public class ProjectFilterTests
{
    [Theory]
    [InlineData("/repo/src/Api/Api.csproj", false)]
    [InlineData("/repo/src/Testing/Testing.csproj", false)]
    [InlineData("/repo/src/Api.Test/Api.Test.csproj", true)]
    [InlineData("/repo/src/Api.IntegrationTests/Api.IntegrationTests.csproj", true)]
    [InlineData("/repo/src/Api.unittest/Api.unittest.csproj", true)]
    [InlineData("/repo/test/Helpers/Helpers.csproj", true)]
    [InlineData("/repo/bitwarden_license/tests/Helpers/Helpers.csproj", true)]
    public void IsTest_MatchesByNameOrFolder(string projectPath, bool expected) =>
        Assert.Equal(expected, ProjectFilter.IsTest(projectPath, "/repo"));

    [Fact]
    public void IsTest_IgnoresFoldersAboveTheRepo() =>
        Assert.False(ProjectFilter.IsTest("/home/test/repo/src/Api/Api.csproj", "/home/test/repo"));

    [Theory]
    [InlineData("""<Project Sdk="Aspire.AppHost.Sdk"><PropertyGroup><OutputType>Exe</OutputType></PropertyGroup></Project>""", true)]
    [InlineData("""<Project Sdk="Microsoft.NET.Sdk"><Sdk Name="Aspire.AppHost.Sdk" Version="9.0.0" /></Project>""", true)]
    [InlineData("""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><IsAspireHost>true</IsAspireHost></PropertyGroup></Project>""", true)]
    [InlineData("""<Project Sdk="Microsoft.NET.Sdk.Web"><PropertyGroup><OutputType>Exe</OutputType></PropertyGroup></Project>""", false)]
    public void IsAspireAppHost_ReadsTheProjectFile(string project, bool expected)
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory("trace-route-tests-").FullName, "Host.csproj");
        try
        {
            File.WriteAllText(path, project);
            Assert.Equal(expected, ProjectFilter.IsAspireAppHost(path));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    [Fact]
    public void Contains_MatchesFilesUnderAProjectFolder()
    {
        string[] projects = ["/repo/test/Api.Test/Api.Test.csproj"];

        Assert.True(ProjectFilter.Contains(projects, "/repo", "test/Api.Test/Controllers/UsersTests.cs"));
        Assert.False(ProjectFilter.Contains(projects, "/repo", "test/Api.TestHelpers/Fake.cs"));
        Assert.False(ProjectFilter.Contains(projects, "/repo", "src/Api/UsersController.cs"));
    }
}
