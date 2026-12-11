using TraceRoute;
using TraceRoute.Analysis;
using TraceRoute.Changes;
using TraceRoute.Output;
using TraceRoute.Sdk;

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
    if (SdkAnalysis.IsRustRepo(repoRoot))
    {
        if (options.DiffPath is not null) throw new InvalidOperationException("In an SDK repo, pass commits (or --routes), not a diff.");
        var sdk = options.RoutesPath is { } routesPath
            ? (await SdkAnalysis.TraceRoutesAsync(git, repoRoot, options.HeadRef, ReadRoutes(routesPath), options.Without, log, cancel.Token)).Report
            : await SdkAnalysis.TraceChangesAsync(git, repoRoot, options.BaseRef!, options.HeadRef, options.Without, log, cancel.Token);
        log.WriteLine($"Done in {clock.Elapsed.TotalSeconds:0.0} s.");
        log.WriteLine();
        if (options.JsonPath is "-")
        {
            SdkOutput.WriteJson(sdk, Console.Out);
            return 0;
        }
        SdkOutput.WriteText(sdk, Console.Out, options.Verbose);
        if (options.JsonPath is { } sdkJson)
        {
            using var json = File.CreateText(sdkJson);
            SdkOutput.WriteJson(sdk, json);
        }
        return 0;
    }
    var solutionPath = options.SolutionPath is { } solution ? Path.GetFullPath(solution) : FindSolution(repoRoot);
    bool Loads(string project) =>
        !ProjectFilter.IsAspireAppHost(project) && (options.IncludeTests || !ProjectFilter.IsTest(project, repoRoot));
    if (options.AllRoutes)
    {
        var (all, _, loadFailures) = await SolutionLoader.LoadAsync(solutionPath, Loads, log, cancel.Token, options.NoCache ? null : git);
        foreach (var failure in loadFailures)
        {
            log.WriteLine($"warning: project failed to load: {failure}");
        }
        foreach (var route in await TraceRoute.Endpoints.Controllers.AllAsync(all, null, cancel.Token))
        {
            Console.Out.WriteLine($"{route}  [{route.Host}]");
        }
        return 0;
    }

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
    log.WriteLine($"  read {files.Count} changed file(s) in {clock.Elapsed.TotalSeconds:0.0} s");
    if (files.Count > 0)
    {
        // Test projects and Aspire app hosts aren't loaded at all: they can't hold a route, and loading and indexing them is slow.
        var (loaded, excluded, failures) = await SolutionLoader.LoadAsync(
            solutionPath,
            Loads,
            log,
            cancel.Token,
            options.NoCache ? null : git);
        log.WriteLine($"  loaded in {clock.Elapsed.TotalSeconds:0.0} s");
        untraced.AddRange(failures.Select(failure => new Remark($"project failed to load: {failure}")));
        bool IsExcluded(string path) => ProjectFilter.Contains(excluded, repoRoot, path);
        var analyzer = new ImpactAnalyzer(
            SolutionLoader.Apply(loaded, repoRoot, changes.BaseOverlay.Where(f => !IsExcluded(f.Path))),
            SolutionLoader.Apply(loaded, repoRoot, changes.HeadOverlay.Where(f => !IsExcluded(f.Path))),
            repoRoot,
            IsExcluded,
            options.MaxDepth,
            options.Without,
            options.ShowFilteredOut);

        report = await analyzer.AnalyzeAsync(files, log, cancel.Token);
        log.WriteLine($"Done in {clock.Elapsed.TotalSeconds:0.0} s. Time inside each methodology:");
        foreach (var line in analyzer.Timings.Summary())
        {
            log.WriteLine($"  {line}");
        }
        if (report.OutOfScope > 0)
        {
            log.WriteLine($"Ignored {report.OutOfScope} change(s) in projects that aren't loaded: tests (--include-tests traces them) and Aspire app hosts.");
        }
        log.WriteLine();
    }

    SdkReport? exports = null;
    if (options.SdkPath is { } sdkPath)
    {
        var sdkGit = new Git(sdkPath);
        var routes = SdkAnalysis.Starts(report.ByRoute().Select(r => (r.Key.Host, r.Key.Verb, r.Key.Template)), report.ByEntry().Select(e => (e.Key.Host, e.Key.Kind))).ToList();
        (exports, var matched) = await SdkAnalysis.TraceRoutesAsync(sdkGit, sdkGit.Run("rev-parse", "--show-toplevel").Trim(), "HEAD", routes, options.Without, log, cancel.Token);
        log.WriteLine($"{matched} of {routes.Count} routes have an SDK client; done in {clock.Elapsed.TotalSeconds:0.0} s.");
        log.WriteLine();
    }
    if (options.JsonPath is "-")
    {
        JsonReport.Write(report, untraced, ignored, Console.Out, exports);
        return 0;
    }
    Report.Write(report, Console.Out, options.Verbose);
    if (exports is not null)
    {
        Console.Out.WriteLine("SDK exports calling those routes");
        SdkOutput.WriteText(exports, Console.Out, options.Verbose);
    }
    if (options.JsonPath is { } jsonPath)
    {
        using var json = File.CreateText(jsonPath);
        JsonReport.Write(report, untraced, ignored, json, exports);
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

/// <summary>Routes from TraceRoute's JSON (its endpoints, whole hosts and IdentityServer entries: <see cref="SdkAnalysis.Starts"/>) or from "VERB /template  [Host]" lines.</summary>
static List<(string Host, string Verb, string Template)> ReadRoutes(string path)
{
    var text = path == "-" ? Console.In.ReadToEnd() : File.ReadAllText(path);
    if (text.TrimStart().StartsWith('{'))
    {
        using var json = System.Text.Json.JsonDocument.Parse(text);
        return [.. SdkAnalysis.Starts(
            json.RootElement.GetProperty("endpoints").EnumerateArray()
                .Select(e => (e.GetProperty("host").GetString()!, e.GetProperty("verb").GetString()!, e.GetProperty("template").GetString()!)),
            new[] { "hosts", "entryPoints" }.SelectMany(section => json.RootElement.TryGetProperty(section, out var list) ? list.EnumerateArray() : default)
                .Select(e => (e.GetProperty("host").GetString()!, e.GetProperty("kind").GetString()!)))];
    }
    return [.. text.Split('\n').Select(l => System.Text.RegularExpressions.Regex.Match(l.Split('#')[0], @"^\s*([A-Z]+) (\S+)\s+\[(\w+)\]")).Where(m => m.Success)
        .Select(m => (m.Groups[3].Value, m.Groups[1].Value, m.Groups[2].Value))];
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
