using Microsoft.CodeAnalysis;
using TraceRoute.Analysis;

namespace TraceRoute.Tests;

public sealed class ProjectCacheTests : IDisposable
{
    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("trace-route-tests-");
    readonly string? _cache = Environment.GetEnvironmentVariable("TRACE_ROUTE_CACHE");

    public ProjectCacheTests() => Environment.SetEnvironmentVariable("TRACE_ROUTE_CACHE", Path.Combine(_dir.FullName, "cache"));

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("TRACE_ROUTE_CACHE", _cache);
        _dir.Delete(recursive: true);
    }

    [Fact]
    public async Task SavedLoad_ComesBackWithTheSameProjectsReferencesAndDocuments_ReadFromDisk()
    {
        (string, string, string)[] files =
        [
            ("Core", "Core/Command.cs", "namespace Core; public class Command { public void Run() { } }"),
            ("Api", "Api/Controller.cs", "namespace Api; public class Controller { public void Go() => new Core.Command().Run(); }"),
        ];
        foreach (var (_, path, source) in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_dir.FullName, path))!);
            File.WriteAllText(Path.Combine(_dir.FullName, path), source);
        }
        var original = TestSolution.CreateAt(_dir.FullName, files);

        ProjectCache.Save("key", original, ["Tools failed to load"]);
        await File.AppendAllTextAsync(Path.Combine(_dir.FullName, "Core/Command.cs"), "\n// edited after the save", TestContext.Current.CancellationToken);
        var (solution, failures) = ProjectCache.TryLoad("key")!.Value;

        Assert.Equal(["Tools failed to load"], failures);
        Assert.Equal(original.Projects.Select(p => (p.Name, p.FilePath, p.ProjectReferences.Count(), p.MetadataReferences.Count)).Order(),
            solution.Projects.Select(p => (p.Name, p.FilePath, p.ProjectReferences.Count(), p.MetadataReferences.Count)).Order());
        var api = solution.Projects.Single(p => p.Name == "Api");
        Assert.Empty((await api.GetCompilationAsync(TestContext.Current.CancellationToken))!.GetDiagnostics(TestContext.Current.CancellationToken).Where(d => d.Severity == DiagnosticSeverity.Error));
        var core = solution.Projects.Single(p => p.Name == "Core").Documents.Single();
        Assert.EndsWith("// edited after the save", (await core.GetTextAsync(TestContext.Current.CancellationToken)).ToString());
        Assert.Null(ProjectCache.TryLoad("other"));
    }

    [Fact]
    public void ADocumentOnlyABuildWouldWrite_IsLeftOut_SoTheCacheStillLoads()
    {
        Directory.CreateDirectory(Path.Combine(_dir.FullName, "Sdk"));
        File.WriteAllText(Path.Combine(_dir.FullName, "Sdk/Client.cs"), "namespace Sdk; public class Client { }");
        var original = TestSolution.CreateAt(_dir.FullName,
            [("Sdk", "Sdk/Client.cs", "namespace Sdk; public class Client { }"), ("Sdk", "Sdk/NativeMethods.g.cs", "namespace Sdk; static class NativeMethods { }")]);

        ProjectCache.Save("key", original, []);

        Assert.Equal(["Client.cs"], ProjectCache.TryLoad("key")!.Value.Solution.Projects.Single().Documents.Select(d => d.Name));
    }
}
