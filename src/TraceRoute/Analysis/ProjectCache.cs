using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace TraceRoute.Analysis;

/// <summary>
/// What MSBuild's design-time build says about each loaded project (options, references, documents), saved after a
/// load and turned back into a <see cref="Solution"/> in an <see cref="AdhocWorkspace"/>: 0.1 s instead of 7-8 s of
/// MSBuild. The key covers what can change that answer besides which C# files exist: the repo's project, props,
/// targets, solution, lock and SDK files (by content), the projects asked for, and the tool and runtime versions.
/// C# files added or deleted since the save are applied to the projects that glob them (SDK projects include every
/// <c>.cs</c> file under their folder), so a change that adds a file still hits. Only a project whose documents were
/// exactly that glob when saved takes new files; one under any other project is a miss, and MSBuild runs. Document
/// text is always read from disk.
/// </summary>
public static class ProjectCache
{
    const int Format = 3;

    public static string Folder => Path.Combine(Sdk.SdkIndexer.Cache, "solutions");

    public static string Key(Git git, string solutionPath, IEnumerable<string> projects)
    {
        var text = new StringBuilder($"{Format} {Environment.Version} {typeof(ProjectCache).Assembly.ManifestModule.ModuleVersionId} {solutionPath}\n");
        foreach (var project in projects.Order(StringComparer.Ordinal)) text.Append(project).Append('\n');
        text.Append(git.Run("ls-files", "-s", "--", "*.csproj", "*.props", "*.targets", "*.sln", "*.slnx", "global.json", "NuGet.config", "nuget.config", "packages.lock.json"));
        text.Append(git.Run("diff", "--name-only", "HEAD", "--", "*.csproj", "*.props", "*.targets", "packages.lock.json")); // uncommitted project edits
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())))[..32];
    }

    /// <summary>
    /// Every C# file git tracks or would add (ignored ones, like build output, aren't), as full paths under git's root:
    /// symlinks resolved, as in the solution's project paths. From the path given (macOS's <c>/tmp</c> is
    /// <c>/private/tmp</c>) no added file matched a project, and cache hits silently left them out.
    /// </summary>
    public static HashSet<string> SourceFiles(Git git)
    {
        var root = git.Run("rev-parse", "--show-toplevel").Trim();
        return [.. git.Run("ls-files", "-z", "--full-name", "--cached", "--others", "--exclude-standard", "--", ":(top)*.cs")
            .Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Select(path => Path.GetFullPath(Path.Combine(root, path)))];
    }

    /// <param name="sources">The C# files there are now (see <see cref="SourceFiles"/>).</param>
    public static (Solution Solution, IReadOnlyList<string> Failures)? TryLoad(string key, IReadOnlySet<string> sources)
    {
        var path = Path.Combine(Folder, $"{key}.json");
        if (!File.Exists(path)) return null;
        var cached = JsonSerializer.Deserialize<Cached>(File.ReadAllText(path))!;
        var known = cached.Projects.SelectMany(p => p.Documents.Concat(p.Generated).Concat(p.Excluded)).ToHashSet();
        var documents = new Dictionary<CachedProject, List<string>>();
        foreach (var project in cached.Projects)
        {
            // A source file deleted since is gone from its project; build output (obj/) cleaned since is a miss.
            if (project.Documents.Any(d => !File.Exists(d) && !Globs(project.FilePath, d))) return null;
            documents[project] = [.. project.Documents.Where(File.Exists)];
        }
        foreach (var added in sources.Where(s => !known.Contains(s)))
        {
            var owners = cached.Projects.Where(p => Globs(p.FilePath, added)).ToList();
            if (owners.Any(p => p.Excluded.Count > 0)) return null; // it might leave this one out too
            if (owners.Count > 0 && !SolutionLoader.IsGeneratedFile(added))
            {
                owners.ForEach(p => documents[p].Add(added));
            }
        }

        var workspace = new AdhocWorkspace(); // not disposed: the solution keeps using its services
        var ids = cached.Projects.ToDictionary(p => p.FilePath, _ => ProjectId.CreateNewId());
        var infos = cached.Projects.Select(p => ProjectInfo.Create(
            ids[p.FilePath], VersionStamp.Default, p.Name, p.AssemblyName, LanguageNames.CSharp, p.FilePath, p.OutputFilePath,
            new CSharpCompilationOptions((OutputKind)p.OutputKind, allowUnsafe: p.AllowUnsafe, nullableContextOptions: (NullableContextOptions)p.Nullable),
            new CSharpParseOptions((LanguageVersion)p.LanguageVersion, preprocessorSymbols: p.Symbols).WithFeatures(p.Features),
            documents[p].Select(d => DocumentInfo.Create(DocumentId.CreateNewId(ids[p.FilePath]), Path.GetFileName(d), loader: new FileTextLoader(d, null), filePath: d)),
            p.ProjectReferences.Where(ids.ContainsKey).Select(r => new ProjectReference(ids[r])),
            p.MetadataReferences.Select(r => MetadataReference.CreateFromFile(r))));
        return (workspace.AddSolution(SolutionInfo.Create(SolutionId.CreateNewId(), VersionStamp.Default, null, infos)), cached.Failures);
    }

    /// <param name="loaded">The solution as MSBuild loaded it, before checked-in generated code was dropped from <paramref name="solution"/>.</param>
    /// <param name="sources">The C# files there are (see <see cref="SourceFiles"/>).</param>
    public static void Save(string key, Solution loaded, Solution solution, IReadOnlyList<string> failures, IReadOnlySet<string> sources)
    {
        var projects = solution.Projects.Where(p => p.Language == LanguageNames.CSharp && p.FilePath is not null).Select(p =>
        {
            var documents = p.Documents.Select(d => d.FilePath).OfType<string>().ToHashSet();
            var all = loaded.GetProject(p.Id)?.Documents.Select(d => d.FilePath).OfType<string>().ToHashSet() ?? documents;
            return new CachedProject(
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
                [.. documents.Where(File.Exists)], // a Compile item can name a file only a build makes
                [.. all.Except(documents)],
                // C# files under its folder it doesn't compile (Compile Remove, default items off). With none, it takes new
                // ones. Files from elsewhere (a package's content, a linked file) don't say: the Api projects all have one.
                [.. sources.Where(s => Globs(p.FilePath!, s)).Except(all)],
                [.. p.ProjectReferences.Select(r => solution.GetProject(r.ProjectId)?.FilePath).OfType<string>()],
                [.. p.MetadataReferences.OfType<PortableExecutableReference>().Select(r => r.FilePath).OfType<string>()]);
        }).ToList();
        Directory.CreateDirectory(Folder);
        var path = Path.Combine(Folder, $"{key}.json");
        File.WriteAllText(path + ".partial", JsonSerializer.Serialize(new Cached(projects, failures)));
        File.Move(path + ".partial", path, true);
    }

    /// <summary>Whether an SDK project's default glob includes <paramref name="file"/>: a C# file under its folder, not in its build output or a hidden folder.</summary>
    static bool Globs(string project, string file) =>
        file.StartsWith(Path.GetDirectoryName(project) + Path.DirectorySeparatorChar, StringComparison.Ordinal)
        && !InBuildOutput(project, file)
        && !Path.GetRelativePath(Path.GetDirectoryName(project)!, file).Split(Path.DirectorySeparatorChar).Any(segment => segment.StartsWith('.'));

    static bool InBuildOutput(string project, string file) =>
        Path.GetRelativePath(Path.GetDirectoryName(project)!, file).Split(Path.DirectorySeparatorChar)[0] is "bin" or "obj";

    sealed record Cached(List<CachedProject> Projects, IReadOnlyList<string> Failures);

    sealed record CachedProject(
        string Name, string AssemblyName, string FilePath, string? OutputFilePath, int OutputKind, bool AllowUnsafe, int Nullable, int LanguageVersion,
        List<string> Symbols, Dictionary<string, string> Features, List<string> Documents, List<string> Generated, List<string> Excluded,
        List<string> ProjectReferences, List<string> MetadataReferences);
}
