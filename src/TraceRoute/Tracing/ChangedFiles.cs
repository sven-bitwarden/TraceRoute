using Microsoft.CodeAnalysis;
using TraceRoute.Analysis;
using TraceRoute.Changes;

namespace TraceRoute.Tracing;

/// <summary>What every change of the trace shares: the repo, its database projects, and the files that changed.</summary>
public sealed class ChangedFiles
{
    readonly Lazy<(List<string> Folders, List<string> Scripts)> _database;

    public ChangedFiles(string repoRoot, IReadOnlyList<FileChange> files)
    {
        RepoRoot = repoRoot;
        _database = new(() => SqlObjects.DatabaseProjects(repoRoot));
        Changed = files.Select(f => Path.GetFullPath(Path.Combine(repoRoot, f.Path))).ToHashSet();
        Mirrored = files.Where(f => ChangeSet.IsSql(f.Path) && InDatabaseProject(f.Path))
            .SelectMany(f => SqlObjects.Defined(f.OldText).Concat(SqlObjects.Defined(f.NewText)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public string RepoRoot { get; }

    /// <summary>The full paths of every changed file.</summary>
    public IReadOnlySet<string> Changed { get; }

    /// <summary>SQL objects a changed database-project script defines: a Migrator script in the same change only mirrors them.</summary>
    public IReadOnlySet<string> Mirrored { get; }

    public IReadOnlyList<string> DatabaseScripts => _database.Value.Scripts;

    public bool InDatabaseProject(string path) => _database.Value.Folders.Any(folder => path.StartsWith(folder, StringComparison.Ordinal));
}
