using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace TraceRoute.Analysis;

/// <summary>
/// What MSBuild's design-time build says about each loaded project (options, references, documents), saved after a
/// load and turned back into a <see cref="Solution"/> in an <see cref="AdhocWorkspace"/>: 0.1 s instead of 7-8 s of
/// MSBuild. The key covers everything that can change that answer: the repo's project, props, targets, solution,
/// lock and SDK files (by content), the list of C# files (the projects glob them), the projects asked for, and the
/// tool and runtime versions. Document text is always read from disk.
/// </summary>
public static class ProjectCache
{
    const int Format = 1;

    public static string Folder => Path.Combine(Sdk.SdkIndexer.Cache, "solutions");

    public static string Key(Git git, string solutionPath, IEnumerable<string> projects)
    {
        var text = new StringBuilder($"{Format} {Environment.Version} {typeof(ProjectCache).Assembly.ManifestModule.ModuleVersionId} {solutionPath}\n");
        foreach (var project in projects.Order(StringComparer.Ordinal)) text.Append(project).Append('\n');
        text.Append(git.Run("ls-files", "-s", "--", "*.csproj", "*.props", "*.targets", "*.sln", "*.slnx", "global.json", "NuGet.config", "nuget.config", "packages.lock.json"));
        text.Append(git.Run("ls-files", "--cached", "--others", "--exclude-standard", "--", "*.cs"));
        text.Append(git.Run("diff", "--name-only", "HEAD", "--", "*.csproj", "*.props", "*.targets", "packages.lock.json")); // uncommitted project edits
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())))[..32];
    }

    public static (Solution Solution, IReadOnlyList<string> Failures)? TryLoad(string key)
    {
        var path = Path.Combine(Folder, $"{key}.json");
        if (!File.Exists(path)) return null;
        var cached = JsonSerializer.Deserialize<Cached>(File.ReadAllText(path))!;
        if (cached.Projects.SelectMany(p => p.Documents).Any(d => !File.Exists(d))) return null; // build output (obj/) cleaned since

        var workspace = new AdhocWorkspace(); // not disposed: the solution keeps using its services
        var ids = cached.Projects.ToDictionary(p => p.FilePath, _ => ProjectId.CreateNewId());
        var infos = cached.Projects.Select(p => ProjectInfo.Create(
            ids[p.FilePath], VersionStamp.Default, p.Name, p.AssemblyName, LanguageNames.CSharp, p.FilePath, p.OutputFilePath,
            new CSharpCompilationOptions((OutputKind)p.OutputKind, allowUnsafe: p.AllowUnsafe, nullableContextOptions: (NullableContextOptions)p.Nullable),
            new CSharpParseOptions((LanguageVersion)p.LanguageVersion, preprocessorSymbols: p.Symbols).WithFeatures(p.Features),
            p.Documents.Select(d => DocumentInfo.Create(DocumentId.CreateNewId(ids[p.FilePath]), Path.GetFileName(d), loader: new FileTextLoader(d, null), filePath: d)),
            p.ProjectReferences.Where(ids.ContainsKey).Select(r => new ProjectReference(ids[r])),
            p.MetadataReferences.Select(r => MetadataReference.CreateFromFile(r))));
        return (workspace.AddSolution(SolutionInfo.Create(SolutionId.CreateNewId(), VersionStamp.Default, null, infos)), cached.Failures);
    }

    public static void Save(string key, Solution solution, IReadOnlyList<string> failures)
    {
        var projects = solution.Projects.Where(p => p.Language == LanguageNames.CSharp && p.FilePath is not null).Select(p => new CachedProject(
            p.Name,
            p.AssemblyName,
            p.FilePath!,
            p.OutputFilePath,
            (int)(p.CompilationOptions?.OutputKind ?? OutputKind.DynamicallyLinkedLibrary),
            p.CompilationOptions is CSharpCompilationOptions { AllowUnsafe: true },
            (int)(p.CompilationOptions?.NullableContextOptions ?? NullableContextOptions.Disable),
            (int)((p.ParseOptions as CSharpParseOptions)?.LanguageVersion ?? LanguageVersion.Default),
            [.. p.ParseOptions?.PreprocessorSymbolNames ?? []],
            p.ParseOptions?.Features.ToDictionary() ?? [],
            [.. p.Documents.Select(d => d.FilePath).OfType<string>().Where(File.Exists)], // a Compile item can name a file only a build makes
            [.. p.ProjectReferences.Select(r => solution.GetProject(r.ProjectId)?.FilePath).OfType<string>()],
            [.. p.MetadataReferences.OfType<PortableExecutableReference>().Select(r => r.FilePath).OfType<string>()])).ToList();
        Directory.CreateDirectory(Folder);
        var path = Path.Combine(Folder, $"{key}.json");
        File.WriteAllText(path + ".partial", JsonSerializer.Serialize(new Cached(projects, failures)));
        File.Move(path + ".partial", path, true);
    }

    sealed record Cached(List<CachedProject> Projects, IReadOnlyList<string> Failures);

    sealed record CachedProject(
        string Name, string AssemblyName, string FilePath, string? OutputFilePath, int OutputKind, bool AllowUnsafe, int Nullable, int LanguageVersion,
        List<string> Symbols, Dictionary<string, string> Features, List<string> Documents, List<string> ProjectReferences, List<string> MetadataReferences);
}
