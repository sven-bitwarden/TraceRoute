using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Text;
using Microsoft.VisualStudio.SolutionPersistence.Serializer;
using TraceRoute.Changes;

namespace TraceRoute.Analysis;

public static class SolutionLoader
{
    /// <summary>Loads the solution without the projects <paramref name="include"/> rejects, and without checked-in generated code.</summary>
    /// <param name="include">Takes a project's full path.</param>
    /// <returns>The solution, the full paths of the projects left out, and MSBuild's messages for projects that failed to load.</returns>
    /// <param name="cache">The repo, to reuse a load cached by <see cref="ProjectCache"/>; null always runs MSBuild.</param>
    public static async Task<(Solution Solution, IReadOnlyList<string> Excluded, IReadOnlyList<string> Failures)> LoadAsync(
        string solutionPath, Func<string, bool> include, TextWriter log, CancellationToken ct, Git? cache = null)
    {
        var listed = await ProjectPathsAsync(solutionPath, ct);
        // Only C# projects can hold what's traced; MSBuildWorkspace reports the rest (.sqlproj, .dcproj) as load failures.
        var projects = listed.Where(p => p.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)).ToList();
        var excluded = projects.Where(p => !include(p)).ToList();
        var key = cache is null ? null : ProjectCache.Key(cache, solutionPath, projects.Except(excluded));
        var sources = cache is null ? null : ProjectCache.SourceFiles(cache);
        if (key is not null && ProjectCache.TryLoad(key, sources!) is var (cachedSolution, cachedFailures))
        {
            log.WriteLine($"Loaded {Path.GetFileName(solutionPath)} from the project cache");
            return (cachedSolution, excluded, cachedFailures);
        }
        log.WriteLine(excluded.Count == 0
            ? $"Loading {Path.GetFileName(solutionPath)}..."
            : $"Loading {Path.GetFileName(solutionPath)} without {excluded.Count} test or app-host project(s)...");

        // A smaller solution is the only way to keep MSBuild from design-time building the excluded projects.
        var filtered = projects.Count == listed.Count && excluded.Count == 0 ? null : Directory.CreateTempSubdirectory("trace-route-");
        Solution solution;
        IReadOnlyList<string> failures;
        try
        {
            var path = solutionPath;
            if (filtered is not null)
            {
                path = Path.Combine(filtered.FullName, Path.GetFileNameWithoutExtension(solutionPath) + ".slnx");
                new XElement("Solution", projects.Except(excluded).Select(p => new XElement("Project", new XAttribute("Path", p)))).Save(path);
            }
            (solution, failures) = await OpenAsync(path, log, ct);
        }
        finally
        {
            filtered?.Delete(recursive: true);
        }

        var withoutGenerated = await WithoutGeneratedCodeAsync(solution, ct);
        if (key is not null) ProjectCache.Save(key, solution, withoutGenerated, failures, sources!);
        var dropped = solution.Projects.Sum(p => p.DocumentIds.Count) - withoutGenerated.Projects.Sum(p => p.DocumentIds.Count);
        if (dropped > 0)
        {
            log.WriteLine($"  ignoring {dropped} generated file(s)");
        }
        return (withoutGenerated, excluded, failures);
    }

    /// <summary>Full paths of the projects a .sln or .slnx lists.</summary>
    public static async Task<IReadOnlyList<string>> ProjectPathsAsync(string solutionPath, CancellationToken ct)
    {
        var serializer = SolutionSerializers.GetSerializerByMoniker(solutionPath)
            ?? throw new InvalidOperationException($"{solutionPath} isn't a .sln or .slnx.");
        var model = await serializer.OpenAsync(solutionPath, ct);
        var directory = Path.GetDirectoryName(Path.GetFullPath(solutionPath))!;
        return [.. model.SolutionProjects.Select(p => Path.GetFullPath(Path.Combine(directory, p.FilePath.Replace('\\', Path.DirectorySeparatorChar))))];
    }

    /// <summary>
    /// Drops checked-in generated code, such as EF migration snapshots. It can outweigh the rest of the source, it's slow
    /// to index, and it never calls into the app. Build output under obj/ stays: global usings are generated there.
    /// Drops analyzers and source generators too: the search only reads documents, never generated ones, so running the
    /// generators (Razor's above all) cost 2.5-4 s of compilation per run and changed no output.
    /// </summary>
    public static async Task<Solution> WithoutGeneratedCodeAsync(Solution solution, CancellationToken ct)
    {
        var checkedIn = solution.Projects.SelectMany(p => p.Documents).Where(d => d.FilePath is { } path && !path.Split('/', '\\').Contains("obj"));
        var generated = await Task.WhenAll(checkedIn.Select(async d => IsGenerated(await HeadAsync(d, ct)) ? d.Id : null));
        return solution.ProjectIds.Aggregate(solution, (s, id) => s.WithProjectAnalyzerReferences(id, []))
            .RemoveDocuments([.. generated.OfType<DocumentId>()]);
    }

    /// <summary>The start of the file, from disk when it's there: loading the full text of 60 MB of migrations took 2 s.</summary>
    static async Task<string> HeadAsync(Document document, CancellationToken ct)
    {
        if (!File.Exists(document.FilePath))
        {
            return (await document.GetTextAsync(ct)).ToString();
        }
        using var reader = File.OpenText(document.FilePath);
        var head = new char[4096];
        return new string(head, 0, reader.ReadBlock(head));
    }

    /// <summary>Whether the file on disk is generated code, which is never traced (see <see cref="WithoutGeneratedCodeAsync"/>).</summary>
    public static bool IsGeneratedFile(string path)
    {
        using var reader = File.OpenText(path);
        var head = new char[4096];
        return IsGenerated(new string(head, 0, reader.ReadBlock(head)));
    }

    /// <summary>The compiler's convention: an &lt;auto-generated&gt; marker in the file's leading comments.</summary>
    static bool IsGenerated(string head) =>
        head.Split('\n').Select(line => line.Trim())
            .TakeWhile(line => line.Length == 0 || line.StartsWith("//", StringComparison.Ordinal))
            .Any(line => line.Contains("<auto-generated", StringComparison.OrdinalIgnoreCase) || line.Contains("<autogenerated", StringComparison.OrdinalIgnoreCase));

    static async Task<(Solution, IReadOnlyList<string> Failures)> OpenAsync(string solutionPath, TextWriter log, CancellationToken ct)
    {
        // Not disposed: the returned solution keeps using the workspace's services.
        var workspace = MSBuildWorkspace.Create();
        var failures = new List<string>();
        workspace.RegisterWorkspaceFailedHandler(e =>
        {
            if (e.Diagnostic.Kind == WorkspaceDiagnosticKind.Failure)
            {
                lock (failures)
                {
                    failures.Add(e.Diagnostic.Message);
                }
            }
        });

        var solution = await workspace.OpenSolutionAsync(solutionPath, progress: new LoadProgress(log), cancellationToken: ct);
        log.WriteLine();
        if (failures.Count > 0)
        {
            log.WriteLine($"  {failures.Count} project load failure(s); results may be incomplete:");
            foreach (var failure in failures)
            {
                log.WriteLine($"    {failure}");
            }
        }
        return (solution, failures);
    }

    /// <summary>Rewrites documents so the solution reflects one side of the change.</summary>
    public static Solution Apply(Solution solution, string repoRoot, IEnumerable<FileVersion> files)
    {
        foreach (var file in files)
        {
            var path = Path.GetFullPath(Path.Combine(repoRoot, file.Path));
            var ids = solution.GetDocumentIdsWithFilePath(path);

            if (file.Text is null)
            {
                solution = solution.RemoveDocuments(ids);
            }
            else if (ids.Length > 0)
            {
                solution = ids.Aggregate(solution, (s, id) => s.WithDocumentText(id, SourceText.From(file.Text)));
            }
            else if (OwningProject(solution, path) is { } project)
            {
                solution = solution.AddDocument(DocumentId.CreateNewId(project.Id), Path.GetFileName(path), SourceText.From(file.Text), filePath: path);
            }
        }
        return solution;
    }

    /// <summary>The C# project whose directory most specifically contains <paramref name="path"/>.</summary>
    static Project? OwningProject(Solution solution, string path) =>
        solution.Projects
            .Where(p => p.Language == LanguageNames.CSharp && p.FilePath is not null
                        && path.StartsWith(Path.GetDirectoryName(p.FilePath) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            .MaxBy(p => p.FilePath!.Length);

    sealed class LoadProgress(TextWriter log) : IProgress<ProjectLoadProgress>
    {
        int _loaded;

        public void Report(ProjectLoadProgress value)
        {
            if (value.Operation == ProjectLoadOperation.Resolve)
            {
                log.Write($"\r  loaded {Interlocked.Increment(ref _loaded)} projects");
            }
        }
    }
}
