using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;

namespace TraceRoute.Analysis;

/// <summary>
/// The solution's executables (web hosts and CLIs) and the projects they run. A change that isn't code (a project or
/// lock file, settings, a view) changes what every executable that includes its project runs.
/// </summary>
public sealed class Hosts(Solution solution)
{
    readonly ConcurrentDictionary<ProjectId, Lazy<Task<IReadOnlyList<ISymbol>>>> _entries = new();

    /// <summary>The loaded project whose folder holds the file (a full path), the innermost when folders nest.</summary>
    public Project? ProjectOf(string path) =>
        solution.Projects
            .Where(p => Path.GetDirectoryName(p.FilePath) is { } folder && path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            .MaxBy(p => p.FilePath!.Length);

    /// <summary>
    /// The loaded projects a changed file is part of: the one whose folder holds it, or for a <c>Directory.Build</c> file,
    /// every project under its folder.
    /// </summary>
    public IReadOnlyList<Project> ProjectsOf(string path) =>
        Changes.ChangeSet.IsDirectoryBuildFile(path)
            ? [.. solution.Projects.Where(p => Path.GetDirectoryName(p.FilePath) is { } folder && (folder + Path.DirectorySeparatorChar).StartsWith(Path.GetDirectoryName(path) + Path.DirectorySeparatorChar, StringComparison.Ordinal))]
            : ProjectOf(path) is { } project ? [project] : [];

    /// <summary>The <c>Main</c> methods of the executables that are, or depend on, <paramref name="project"/>.</summary>
    public Task<IReadOnlyList<ISymbol>> EntriesAsync(Project project, CancellationToken ct) =>
        _entries.GetOrAdd(project.Id, _ => new(() => FindEntriesAsync(project, ct))).Value;

    async Task<IReadOnlyList<ISymbol>> FindEntriesAsync(Project project, CancellationToken ct)
    {
        var entries = new List<ISymbol>();
        foreach (var id in solution.GetProjectDependencyGraph().GetProjectsThatTransitivelyDependOnThisProject(project.Id).Prepend(project.Id))
        {
            var candidate = solution.GetProject(id)!;
            if (candidate.CompilationOptions?.OutputKind is OutputKind.ConsoleApplication or OutputKind.WindowsApplication
                && (await candidate.GetCompilationAsync(ct))?.GetEntryPoint(ct) is { } main)
            {
                entries.Add(main);
            }
        }
        return [.. entries.OrderBy(e => e.ContainingAssembly.Name, StringComparer.Ordinal)];
    }
}
