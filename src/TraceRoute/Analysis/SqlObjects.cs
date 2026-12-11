using System.Text.RegularExpressions;

namespace TraceRoute.Analysis;

/// <summary>
/// Database objects in .sql files: what a file defines, and which other objects use them. C# reaches the database
/// through stored procedure and function names in string literals (see <see cref="References.NamedInStringsAsync"/>).
/// </summary>
public static partial class SqlObjects
{
    /// <summary>
    /// The repository's database projects: the folders holding a .sqlproj (repo-relative, ending in '/'), and the text
    /// of every .sql file in them.
    /// </summary>
    public static (List<string> Folders, List<string> Scripts) DatabaseProjects(string repoRoot)
    {
        var folders = !Directory.Exists(repoRoot) ? []
            : Directory.EnumerateFiles(repoRoot, "*.sqlproj", new EnumerationOptions { RecurseSubdirectories = true }).Select(Path.GetDirectoryName).OfType<string>().ToList();
        return ([.. folders.Select(f => Path.GetRelativePath(repoRoot, f).Replace('\\', '/') + "/")],
            [.. folders.SelectMany(f => Directory.EnumerateFiles(f, "*.sql", SearchOption.AllDirectories)).Select(File.ReadAllText)]);
    }

    /// <summary>The procedures, functions, views, tables and types the script creates or alters.</summary>
    public static IEnumerable<string> Defined(string? script) =>
        script is null ? [] : Definition().Matches(WithoutComments(script)).Select(m => m.Groups["name"].Value).Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The objects a script changes: those it creates or alters (<see cref="Defined"/>), drops, or adds or removes
    /// an index on. A Migrator script that drops a procedure the database project deletes, or indexes a table whose
    /// script changes too, only mirrors that change (#7400, #8879, #7732).
    /// </summary>
    public static IEnumerable<string> Changed(string? script) =>
        script is null ? [] : Defined(script).Concat(Touch().Matches(WithoutComments(script)).Select(m => m.Groups["name"].Value)).Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The objects a script's change affects: <paramref name="names"/>, the ones it defines, and every object that uses
    /// them, transitively (the views over a changed view, the procedures that read it). A table or view change that only
    /// adds <paramref name="columns"/> (see <see cref="AddedColumns"/>) reaches less: the scripts that use it and name a
    /// new column or insert into it. A reader that selects every column hands the new one to C#, where only a property
    /// of its name receives it; the caller passes null when one exists outside the PR. An update or delete of other
    /// columns can't tell. A view or table that names a new column must change in the same PR, so it's traced as that
    /// change, not followed here. <paramref name="scripts"/> are the database project's files.
    /// </summary>
    public static IReadOnlyList<string> Affected(IReadOnlyCollection<string> names, IReadOnlySet<string>? columns, IEnumerable<string> scripts)
    {
        var parsed = scripts.Select(WithoutComments).Select(script => (
            Text: script,
            Words: Word().Matches(script).Select(m => m.Value).ToHashSet(StringComparer.OrdinalIgnoreCase),
            Defined: Definition().Matches(script).Select(m => (Name: m.Groups["name"].Value, Kind: m.Groups["kind"].Value.ToUpperInvariant())).ToList()))
            .ToList();

        var all = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>(columns is null
            ? UsersOf(names)
            : parsed.Where(p => names.Any(name => p.Words.Contains(name) && (p.Words.Overlaps(columns) || InsertsInto(p.Text, name))))
                .SelectMany(p => p.Defined).Where(d => all.Add(d.Name) && d.Kind is not ("TABLE" or "VIEW")).Select(d => d.Name).ToList());
        while (queue.TryDequeue(out var name))
        {
            foreach (var user in UsersOf([name]))
            {
                queue.Enqueue(user);
            }
        }
        return [.. all.Order(StringComparer.OrdinalIgnoreCase)];

        List<string> UsersOf(IEnumerable<string> names) =>
            [.. parsed.Where(p => names.Any(p.Words.Contains)).SelectMany(p => p.Defined).Select(d => d.Name).Where(all.Add)];
    }

    static bool InsertsInto(string script, string name) =>
        Regex.IsMatch(script, $@"\b(?:INSERT|MERGE)\s+(?:INTO\s+)?(?:\[?\w+\]?\.)?\[?{Regex.Escape(name)}\b", RegexOptions.IgnoreCase);

    /// <summary>
    /// The columns a table or view change adds, or null when it changes anything else. Lines compare trimmed and without
    /// a trailing comma, so appending to a column list only adds a line. An added line must be a column: <c>[Name] TYPE</c>
    /// in a table, <c>[Name]</c>, <c>O.[Name]</c> or <c>... AS [Name]</c> in a select list.
    /// </summary>
    public static HashSet<string>? AddedColumns(string? before, string? after)
    {
        if (before is null || after is null || !Definition().Matches(after).Any(m => m.Groups["kind"].Value.ToUpperInvariant() is "TABLE" or "VIEW"))
        {
            return null;
        }
        var (old, @new) = (Lines(before), Lines(after));
        var added = @new.Except(old).Select(line => Column().Match(line)).ToList();
        return old.Except(@new).Any() || added.Count == 0 || !added.All(m => m.Success)
            ? null
            : added.Select(m => m.Groups["name"].Value).ToHashSet(StringComparer.OrdinalIgnoreCase);

        static HashSet<string> Lines(string text) =>
            WithoutComments(text).Split('\n').Select(line => line.Trim().TrimEnd(',').TrimEnd()).Where(line => line.Length > 0).ToHashSet();
    }

    /// <summary>
    /// Whether every batch a change adds or removes creates a non-unique nonclustered index: that changes how fast
    /// a query runs, not what it returns (#8933's index reached 520 routes through every procedure reading the table). A
    /// unique index can reject writes, and a clustered one reorders the table, so those still count. A table script
    /// drops an index by losing its batch; a <c>DROP INDEX</c> can't show whether it was unique.
    /// </summary>
    public static bool OnlyIndexes(string? before, string? after)
    {
        if (before is null || after is null)
        {
            return false;
        }
        var (old, @new) = (Batches(before), Batches(after));
        var changed = @new.Where(b => !old.Remove(b)).Concat(old).ToList();
        return changed.Count > 0 && changed.All(b => Index().IsMatch(b));

        static List<string> Batches(string text) =>
            [.. Go().Split(WithoutComments(text)).Select(b => Whitespace().Replace(b, " ").Trim()).Where(b => b.Length > 0)];
    }

    [GeneratedRegex(@"\bDROP\s+(?:PROCEDURE|PROC|FUNCTION|VIEW|TABLE|TYPE)\s+(?:IF\s+EXISTS\s+)?(?:\[?\w+\]?\.)?\[?(?<name>\w+)\]?|\bINDEX\s+\[?\w+\]?\s+ON\s+(?:\[?\w+\]?\.)?\[?(?<name>\w+)\]?", RegexOptions.IgnoreCase)]
    private static partial Regex Touch();

    [GeneratedRegex(@"^CREATE\s+(?:NONCLUSTERED\s+)?INDEX\s", RegexOptions.IgnoreCase)]
    private static partial Regex Index();

    [GeneratedRegex(@"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex Go();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"\b(?:CREATE|ALTER)\s+(?:OR\s+ALTER\s+)?(?<kind>PROCEDURE|PROC|FUNCTION|VIEW|TABLE|TYPE)\s+(?:\[?\w+\]?\.)?\[?(?<name>\w+)\]?", RegexOptions.IgnoreCase)]
    private static partial Regex Definition();

    [GeneratedRegex(@"^\[(?<name>\w+)\]\s+[A-Za-z]|^(?:\w+\.)?\[(?<name>\w+)\]$|^(?:\w+\.)?\[\w+\]\s+AS\s+\[(?<name>\w+)\]$", RegexOptions.IgnoreCase)]
    private static partial Regex Column();

    [GeneratedRegex(@"\w+")]
    private static partial Regex Word();

    /// <summary>A comment can name anything: #8888's table script names a procedure that uses its index.</summary>
    static string WithoutComments(string script) => Comment().Replace(script, "");

    [GeneratedRegex(@"--[^\n]*|/\*.*?\*/", RegexOptions.Singleline)]
    private static partial Regex Comment();
}
