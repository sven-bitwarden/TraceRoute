using TraceRoute.Changes;

namespace TraceRoute.Tracing.Seeds;

/// <summary>Any other file in a project (a project or lock file, settings, a view) reaches every executable that includes the project.</summary>
public sealed class ProjectFileSeed : SeedMethodology
{
    public override string Description => "A file that isn't code reaches every executable that includes its project.";

    public override IReadOnlyCollection<Type> Dependencies => [typeof(MailTemplateSeed)];

    public override bool ShouldRun(ChangeContext change) => change.FileChange is { } file && !ChangeSet.IsSql(file.Path);

    public override async Task<SeedResult?> RunAsync(ChangeContext change, CancellationToken ct)
    {
        if (change.Graph.Hosts.ProjectOf(Path.GetFullPath(Path.Combine(change.Files.RepoRoot, change.File))) is not { } project)
        {
            return NotTraced("not C# or SQL, and in no project");
        }
        var entries = await change.Graph.Hosts.EntriesAsync(project, ct);
        return entries.Count == 0 ? Ignored("no executable includes its project") : Starts(entries);
    }
}
