using System.Diagnostics;
using System.Text.RegularExpressions;
using TraceRoute.Tracing;

namespace TraceRoute.Sdk;

/// <summary>
/// The SDK side of the tool (bitwarden/sdk-internal): which wasm and UniFFI exports a Rust change, or a set of server
/// routes, can reach. See AGENTS.md, "SDK".
/// </summary>
public static partial class SdkAnalysis
{
    /// <summary>Whether a repository is a Rust workspace rather than a .NET solution.</summary>
    public static bool IsRustRepo(string repoRoot) => File.Exists(Path.Combine(repoRoot, "Cargo.toml"));

    /// <summary>The exports a change between two commits can reach.</summary>
    public static async Task<SdkReport> TraceChangesAsync(Git git, string repoRoot, string baseRef, string headRef, Rules without, TextWriter log, CancellationToken cancel)
    {
        var baseCommit = git.Run("rev-parse", $"{baseRef}^{{commit}}").Trim();
        var headCommit = git.Run("rev-parse", $"{headRef}^{{commit}}").Trim();
        var workspace = await LoadAsync(git, repoRoot, baseCommit, log, cancel);
        var tracer = new SdkTracer(workspace, without);

        var changed = git.Run("diff", "--name-status", "--no-renames", baseCommit, headCommit).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Split('\t')[^1]).ToList();
        var head = git.ReadFiles(headCommit, changed);
        foreach (var path in changed)
        {
            var (old, @new) = (workspace.Sources.GetValueOrDefault(path), head.GetValueOrDefault(path));
            var change = new RustChangeContext(path, workspace) { Old = old ?? "", New = @new ?? "" };
            if (path.EndsWith(".rs", StringComparison.Ordinal) && !TestPath().IsMatch(path))
            {
                tracer.TraceRust(change with
                {
                    OldItems = old is null ? [] : change.Base?.Items ?? RustSource.Parse(old),
                    Head = @new is null ? null : new RustFile(path, @new, null),
                });
            }
            else if (IsTooling(path))
            {
                tracer.Ignored("not shipped: tests, documentation, tooling or CI", path);
            }
            else if (!tracer.Seed(change))
            {
                tracer.Untraced("not Rust, and not a file the tool knows", path);
            }
        }
        LogTimings(tracer, log);
        return tracer.Report();
    }

    /// <summary>
    /// The exports that can call each route, in the SDK as of <paramref name="commit"/>. A route of verb and template
    /// <c>*</c> stands for every operation of its host (a server host selected whole).
    /// </summary>
    public static async Task<(SdkReport Report, int Matched)> TraceRoutesAsync(
        Git git, string repoRoot, string commit, IEnumerable<(string Host, string Verb, string Template)> routes, Rules without, TextWriter log, CancellationToken cancel)
    {
        var workspace = await LoadAsync(git, repoRoot, git.Run("rev-parse", $"{commit}^{{commit}}").Trim(), log, cancel);
        var operations = ApiOperations.Find(workspace);
        var tracer = new SdkTracer(workspace, without);
        var matched = 0;
        foreach (var (host, verb, template) in routes.Distinct())
        {
            var symbols = ApiOperations.Matching(operations, host, verb, template).Select(o => o.Symbol).Distinct().ToList();
            if (symbols.Count == 0) continue; // the SDK doesn't have a client for it
            matched++;
            tracer.Trace($"{verb} {template}  [{host}]", null, symbols, null);
        }
        LogTimings(tracer, log);
        return (tracer.Report(), matched);
    }

    /// <summary>
    /// What a server trace asks of the SDK: its routes; every operation of a host it selects whole (a startup entry);
    /// and the token endpoint, <c>POST /connect/token</c>, for an IdentityServer entry of Identity (its validators,
    /// grant validators and profile service all run there).
    /// </summary>
    public static IEnumerable<(string Host, string Verb, string Template)> Starts(
        IEnumerable<(string Host, string Verb, string Template)> routes, IEnumerable<(string Host, string Kind)> entries) =>
        routes.Concat(entries.Select(e => e.Kind switch
        {
            Endpoints.EntryPoint.Startup => (e.Host, ApiOperations.WholeHost, ApiOperations.WholeHost),
            "IdentityServer" when e.Host == "Identity" => (e.Host, "POST", "/connect/token"),
            _ => default,
        }).Where(s => s.Host is not null));

    static void LogTimings(SdkTracer tracer, TextWriter log)
    {
        log.WriteLine("  time inside each methodology:");
        foreach (var line in tracer.Timings.Summary()) log.WriteLine($"    {line}");
    }

    static async Task<RustWorkspace> LoadAsync(Git git, string repoRoot, string commit, TextWriter log, CancellationToken cancel)
    {
        var indexPath = await SdkIndexer.IndexAsync(repoRoot, commit, log, cancel);
        var clock = Stopwatch.StartNew();
        var paths = git.Run("ls-tree", "-r", "--name-only", commit).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(p => p.EndsWith(".rs", StringComparison.Ordinal) || p.EndsWith("Cargo.toml", StringComparison.Ordinal) || p == "Cargo.lock").ToList();
        var sources = Task.Run(() => git.ReadFiles(commit, paths), cancel);
        var index = ScipIndex.Load(indexPath);
        var workspace = new RustWorkspace(index, await sources);
        log.WriteLine($"  loaded the SDK at {commit[..10]} in {clock.Elapsed.TotalSeconds:0.0} s");
        return workspace;
    }

    /// <summary>
    /// Tests, documentation, tooling or CI: nothing a binding ships. A hidden folder is tooling (<c>.github</c>), except
    /// <c>.cargo</c>, whose <c>config.toml</c> configures every build.
    /// </summary>
    public static bool IsTooling(string path) => NotShipped().IsMatch(path) || Script().IsMatch(path);

    [GeneratedRegex(@"(^|/)(tests|benches|examples)/")]
    private static partial Regex TestPath();

    [GeneratedRegex(@"(^|/)(\.(?!cargo/)[^/]+|docs?|scripts|support|e2e|test-vectors|memory-testing|tests|benches|examples)/|^[^/]+\.(md|png|hbs|json|js|yml|yaml|txt)$|^(about|deny|clippy|rustfmt|bacon)\.toml$|^LICENSE|\.md$|(^|/)\.[^/]+$")]
    private static partial Regex NotShipped();

    [GeneratedRegex(@"\.(sh|py|ps1|bat)$")]
    private static partial Regex Script();
}
