using TraceRoute;
using TraceRoute.Analysis;
using TraceRoute.Changes;
using TraceRoute.Output;

Options? options;
try
{
    options = Options.Parse(args);
}
catch (ArgumentException e)
{
    Console.Error.WriteLine(e.Message);
    Console.Error.WriteLine();
    Console.Error.WriteLine(Options.Usage);
    return 2;
}
if (options is null)
{
    Console.WriteLine(Options.Usage);
    return 0;
}

using var cancel = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cancel.Cancel();
};
var log = Console.Error;
var clock = System.Diagnostics.Stopwatch.StartNew();

try
{
    var git = new Git(options.RepoPath);
    var repoRoot = git.Run("rev-parse", "--show-toplevel").Trim();
    var solutionPath = options.SolutionPath is { } solution ? Path.GetFullPath(solution) : FindSolution(repoRoot);

    var changes = options.DiffPath is { } diffPath
        ? ChangeSet.FromDiff(diffPath == "-" ? Console.In.ReadToEnd() : File.ReadAllText(diffPath), git, repoRoot)
        : ChangeSet.FromCommits(options.BaseRef!, options.HeadRef, git);

    foreach (var path in changes.Unreadable)
    {
        log.WriteLine($"warning: {path}: couldn't reconstruct the patch (blobs not in this repo, and the working tree matches neither side)");
    }
    List<Remark> untraced = [.. changes.Unreadable.Select(path => new Remark("couldn't reconstruct the change", path))];
    List<Remark> ignored = [];
    List<FileChange> files = [.. changes.Files];
    foreach (var path in changes.Others)
    {
        if (ChangeSet.NotShipped(path) is { } reason)
        {
            ignored.Add(new Remark(reason, path));
        }
        else
        {
            files.Add(new FileChange(path, path, null, null));
        }
    }

    var report = new ImpactReport([], 0);
    if (files.Count > 0)
    {
        // Test projects and Aspire app hosts aren't loaded at all: they can't hold a route, and loading and indexing them is slow.
        var (loaded, excluded, failures) = await SolutionLoader.LoadAsync(
            solutionPath,
            project => !ProjectFilter.IsAspireAppHost(project) && (options.IncludeTests || !ProjectFilter.IsTest(project, repoRoot)),
            log,
            cancel.Token);
        log.WriteLine($"  loaded in {clock.Elapsed.TotalSeconds:0.0} s");
        untraced.AddRange(failures.Select(failure => new Remark($"project failed to load: {failure}")));
        bool IsExcluded(string path) => ProjectFilter.Contains(excluded, repoRoot, path);
        var analyzer = new ImpactAnalyzer(
            SolutionLoader.Apply(loaded, repoRoot, changes.BaseOverlay.Where(f => !IsExcluded(f.Path))),
            SolutionLoader.Apply(loaded, repoRoot, changes.HeadOverlay.Where(f => !IsExcluded(f.Path))),
            repoRoot,
            IsExcluded,
            options.MaxDepth);

        report = await analyzer.AnalyzeAsync(files, log, cancel.Token);
        log.WriteLine($"Done in {clock.Elapsed.TotalSeconds:0.0} s.");
        if (report.OutOfScope > 0)
        {
            log.WriteLine($"Ignored {report.OutOfScope} change(s) in projects that aren't loaded: tests (--include-tests traces them) and Aspire app hosts.");
        }
        log.WriteLine();
    }

    if (options.JsonPath is "-")
    {
        JsonReport.Write(report, untraced, ignored, Console.Out);
        return 0;
    }
    Report.Write(report, Console.Out, options.Verbose);
    if (options.JsonPath is { } jsonPath)
    {
        using var json = File.CreateText(jsonPath);
        JsonReport.Write(report, untraced, ignored, json);
    }
    return 0;
}
catch (OperationCanceledException)
{
    return 130;
}
catch (Exception e) when (e is InvalidOperationException or IOException)
{
    log.WriteLine($"error: {e.Message}");
    return 1;
}

static string FindSolution(string repoRoot)
{
    var solutions = Directory.GetFiles(repoRoot, "*.slnx").ToList();
    if (solutions.Count == 0)
    {
        solutions = [.. Directory.GetFiles(repoRoot, "*.sln").Where(f => f.EndsWith(".sln", StringComparison.OrdinalIgnoreCase))];
    }
    return solutions switch
    {
        [var only] => only,
        [] => throw new InvalidOperationException($"No .sln or .slnx at {repoRoot}; pass --solution."),
        _ => throw new InvalidOperationException($"Several solutions at {repoRoot}; pass --solution."),
    };
}
