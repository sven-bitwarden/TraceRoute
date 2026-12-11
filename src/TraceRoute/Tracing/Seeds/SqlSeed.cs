using Microsoft.CodeAnalysis;
using TraceRoute.Analysis;
using TraceRoute.Changes;

namespace TraceRoute.Tracing.Seeds;

/// <summary>
/// A changed procedure, function, view, table or type reaches the C# that names it, or names an object that uses it
/// (a procedure reading a changed table). Scripts that define none of those (data fixes) aren't traced.
/// </summary>
public sealed class SqlSeed : SeedMethodology
{
    public override string Description => "A changed SQL object reaches the C# that names it, or names an object using it.";

    public override bool ShouldRun(ChangeContext change) => change.FileChange is { } file && ChangeSet.IsSql(file.Path);

    public override async Task<SeedResult?> RunAsync(ChangeContext change, CancellationToken ct)
    {
        var file = change.FileChange!;
        var mirrored = change.Files.InDatabaseProject(file.Path) ? new HashSet<string>() : change.Files.Mirrored;
        var defined = SqlObjects.Defined(file.NewText).Union(SqlObjects.Defined(file.OldText), StringComparer.OrdinalIgnoreCase).ToList();
        if (defined.Count == 0)
        {
            return NotTraced("SQL that defines no procedure, function, view, table or type");
        }
        var own = defined.Where(name => !mirrored.Contains(name)).ToList();
        if (own.Count == 0)
        {
            return Ignored("mirrors a changed database-project script");
        }
        if (SqlObjects.OnlyIndexes(file.OldText, file.NewText))
        {
            return Ignored("only adds or removes non-unique indexes, which change how fast queries run, not what they return");
        }
        // A new column reaches every reader only when code the PR didn't touch has a property of its name to fill.
        var columns = SqlObjects.AddedColumns(file.OldText, file.NewText);
        if (columns is not null && await change.Graph.References.NamedOutsideAsync(columns, change.Files.Changed))
        {
            columns = null;
        }
        var starts = await change.Graph.References.NamedInStringsAsync(SqlObjects.Affected(own, columns, change.Files.DatabaseScripts), ct);
        return starts.Count == 0 ? Ignored("no C# names it or anything that uses it") : Starts(starts);
    }
}
