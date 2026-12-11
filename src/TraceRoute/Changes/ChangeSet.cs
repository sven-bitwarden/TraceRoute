using TraceRoute.Analysis;

namespace TraceRoute.Changes;

/// <summary>
/// A changed file. Paths are repo-relative; a null path/text means the file doesn't exist on that side. Other files
/// than C#, SQL, project and lock files carry no text: only their path is traced.
/// </summary>
public sealed record FileChange(string? OldPath, string? NewPath, string? OldText, string? NewText)
{
    public string Path => NewPath ?? OldPath!;
}

/// <summary>The content a file must have for the loaded solution to represent one side of the change. Null text removes it.</summary>
public sealed record FileVersion(string Path, string? Text);

/// <param name="Files">Changed C#, SQL, project and lock files with both sides' text.</param>
/// <param name="BaseOverlay">Edits that turn the working tree's solution into the base side.</param>
/// <param name="HeadOverlay">Edits that turn the working tree's solution into the head side.</param>
/// <param name="Others">Other changed files, by path.</param>
/// <param name="Unreadable">Changed C# files whose two sides couldn't be reconstructed, so they aren't analyzed.</param>
public sealed record ChangeSet(
    IReadOnlyList<FileChange> Files,
    IReadOnlyList<FileVersion> BaseOverlay,
    IReadOnlyList<FileVersion> HeadOverlay,
    IReadOnlyList<string> Others,
    IReadOnlyList<string> Unreadable)
{
    public static ChangeSet FromDiff(string diff, Git git, string repoRoot)
    {
        var files = new List<FileChange>();
        var others = new List<string>();
        var unreadable = new List<string>();

        foreach (var patch in UnifiedDiff.Parse(diff))
        {
            var path = patch.Path;
            if (!IsTraced(path))
            {
                others.Add(path);
                continue;
            }
            if (patch.Hunks.Count == 0)
            {
                continue; // pure rename or mode change: no member can differ
            }

            var (oldText, newText) = Reconstruct(patch, git, repoRoot);
            if (oldText is null || newText is null)
            {
                unreadable.Add(path);
                continue;
            }
            files.Add(new FileChange(patch.OldPath, patch.NewPath, patch.OldPath is null ? null : oldText, patch.NewPath is null ? null : newText));
        }

        // The diff only tells us about its own files, so only those get overlaid.
        var csharp = files.Where(f => IsCSharp(f.Path)).ToList();
        var baseOverlay = csharp.SelectMany(f => Side(f.OldPath, f.OldText, f.NewPath)).ToList();
        var headOverlay = csharp.SelectMany(f => Side(f.NewPath, f.NewText, f.OldPath)).ToList();
        return new ChangeSet(files, baseOverlay, headOverlay, others, unreadable);
    }

    public static ChangeSet FromCommits(string baseRef, string headRef, Git git)
    {
        var changed = NameStatus(git, "-M", baseRef, headRef).ToLookup(f => IsTraced(f.NewPath ?? f.OldPath!));
        var traced = changed[true].ToList();
        // One git process per side: a `git show` per file cost 60-80 ms each in the server's repo (9.5 s for #8750).
        var olds = git.ReadFiles(baseRef, [.. traced.Select(f => f.OldPath).OfType<string>()]);
        var news = git.ReadFiles(headRef, [.. traced.Select(f => f.NewPath).OfType<string>()]);
        var files = traced.Select(f => new FileChange(f.OldPath, f.NewPath, f.OldPath is null ? null : olds[f.OldPath], f.NewPath is null ? null : news[f.NewPath])).ToList();

        return new ChangeSet(files, Overlay(git, baseRef), Overlay(git, headRef), [.. changed[false].Select(f => f.NewPath ?? f.OldPath!)], []);
    }

    /// <summary>Everything that differs between the working tree and <paramref name="commit"/>, as edits that undo it.</summary>
    static List<FileVersion> Overlay(Git git, string commit)
    {
        var differing = NameStatus(git, "--no-renames", commit, null).Where(f => IsCSharp(f.NewPath ?? f.OldPath!)).ToList();
        var texts = git.ReadFiles(commit, [.. differing.Select(f => f.OldPath).OfType<string>()]);
        // "added" relative to the commit means the file shouldn't exist in it
        return [.. differing.Select(f => f.OldPath is null ? new FileVersion(f.NewPath!, null) : new FileVersion(f.OldPath, texts[f.OldPath]))];
    }

    /// <summary><c>git diff --name-status</c> as (old, new) path pairs; null means absent on that side.</summary>
    static List<(string? OldPath, string? NewPath)> NameStatus(Git git, string renames, string from, string? to)
    {
        string[] args = to is null ? ["diff", "-z", "--name-status", renames, from] : ["diff", "-z", "--name-status", renames, from, to];
        var tokens = git.Run(args).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var result = new List<(string?, string?)>();
        for (var i = 0; i < tokens.Length;)
        {
            var status = tokens[i++][0];
            switch (status)
            {
                case 'R': result.Add((tokens[i], tokens[i + 1])); i += 2; break;
                case 'C': result.Add((null, tokens[i + 1])); i += 2; break;
                case 'A': result.Add((null, tokens[i++])); break;
                case 'D': result.Add((tokens[i++], null)); break;
                default: result.Add((tokens[i], tokens[i])); i++; break;
            }
        }
        return result;
    }

    static (string? Old, string? New) Reconstruct(FilePatch patch, Git git, string repoRoot)
    {
        var oldText = patch.OldPath is null ? "" : ReadBlob(git, patch.OldBlob);
        var newText = patch.NewPath is null ? "" : ReadBlob(git, patch.NewBlob);

        if (oldText is null && newText is not null)
        {
            oldText = UnifiedDiff.Apply(newText, patch, reverse: true);
        }
        else if (newText is null && oldText is not null)
        {
            newText = UnifiedDiff.Apply(oldText, patch);
        }
        // Neither blob is available: the working tree must hold one side.
        else if (oldText is null && newText is null && System.IO.Path.Combine(repoRoot, patch.Path) is var worktreePath && File.Exists(worktreePath))
        {
            var worktree = File.ReadAllText(worktreePath);
            if (UnifiedDiff.Apply(worktree, patch, reverse: true) is { } reversed)
            {
                (oldText, newText) = (reversed, worktree);
            }
            else if (UnifiedDiff.Apply(worktree, patch) is { } applied)
            {
                (oldText, newText) = (worktree, applied);
            }
        }
        return (oldText, newText);
    }

    static string? ReadBlob(Git git, string? sha) => sha is null ? null : git.TryRun("cat-file", "-p", sha);

    static IEnumerable<FileVersion> Side(string? path, string? text, string? otherPath)
    {
        if (otherPath is not null && otherPath != path)
        {
            yield return new FileVersion(otherPath, null);
        }
        if (path is not null)
        {
            yield return new FileVersion(path, text);
        }
    }

    public static bool IsCSharp(string path) => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);

    public static bool IsSql(string path) => path.EndsWith(".sql", StringComparison.OrdinalIgnoreCase);

    /// <summary>A project, NuGet lock or <c>Directory.Build</c> file: read with its text, since what changed in it decides what it reaches.</summary>
    public static bool IsBuildFile(string path) =>
        path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || IsDirectoryBuildFile(path)
        || System.IO.Path.GetFileName(path).Equals("packages.lock.json", StringComparison.OrdinalIgnoreCase);

    /// <summary><c>Directory.Build.props</c> or <c>.targets</c>: MSBuild imports it into every project under its folder.</summary>
    public static bool IsDirectoryBuildFile(string path) =>
        System.IO.Path.GetFileName(path) is var name && (name.Equals("Directory.Build.props", StringComparison.OrdinalIgnoreCase) || name.Equals("Directory.Build.targets", StringComparison.OrdinalIgnoreCase));

    static bool IsTraced(string path) => IsCSharp(path) || IsSql(path) || IsBuildFile(path) && NotShipped(path) is null;

    /// <summary>
    /// Why a changed file that isn't code can't change what the server does: documentation, repository tooling (dot
    /// files and folders), tests, the solution file, or the MJML that a mail template is built from. Null otherwise.
    /// </summary>
    public static string? NotShipped(string path) => System.IO.Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".md" or ".txt" => "documentation",
        ".sln" or ".slnx" => "solution file",
        ".mjml" => "mail template source (the .hbs built from it ships)",
        ".example" or ".sample" => "an example for developers to copy",
        _ when path.StartsWith('.') || System.IO.Path.GetFileName(path) == "CODEOWNERS" => "repository tooling",
        _ when ProjectFilter.InTestFolder(path) => "test code",
        _ => null,
    };
}
