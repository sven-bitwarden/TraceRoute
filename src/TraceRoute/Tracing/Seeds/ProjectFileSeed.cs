using Microsoft.CodeAnalysis;
using TraceRoute.Analysis;
using TraceRoute.Changes;

namespace TraceRoute.Tracing.Seeds;

/// <summary>
/// Any other file in a project (a project or lock file, settings, a view) reaches every executable that includes the project;
/// a <c>Directory.Build</c> file, every executable that includes a project under its folder.
/// </summary>
public sealed class ProjectFileSeed : SeedMethodology
{
    public override string Description => "A file that isn't code reaches every executable that includes its project.";

    public override bool ShouldRun(ChangeContext change) => change.FileChange is { } file && !ChangeSet.IsSql(file.Path);

    public override async Task<SeedResult?> RunAsync(ChangeContext change, CancellationToken ct)
    {
        var projects = change.Graph.Hosts.ProjectsOf(Path.GetFullPath(Path.Combine(change.Files.RepoRoot, change.File)));
        if (projects.Count == 0)
        {
            return NotTraced("not C# or SQL, and in no project");
        }
        List<ISymbol> entries = [];
        foreach (var project in projects)
        {
            entries.AddRange(await change.Graph.Hosts.EntriesAsync(project, ct));
        }
        return entries.Count == 0 ? Ignored("no executable includes its project") : Starts([.. entries.Distinct(SymbolIdentity.Instance)]);
    }
}
